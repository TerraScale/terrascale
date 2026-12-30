using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Functions.Runtime;
using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Files;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Features.Functions.Egress;
using TerraScale.Server.Features.Functions.History;
using TerraScale.Server.Features.Queues;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Functions.Host;

public sealed record NestedCall(string Function, string? Handler, JsonElement Args);

public sealed class HostServices(
    DocumentEngine engine,
    SystemStore system,
    MetricsAggregator metrics,
    ServerConfig server,
    FunctionSecrets secrets,
    FileCatalogStore catalog,
    FileObjectService files,
    ReplicatedBlobSync blobSync,
    GuardedFetch fetch,
    BillingStore billing,
    PlatformEventBus events,
    FunctionEgress egress,
    Databases.DatabaseCatchUp catchUp,
    Replication.ReplicationCoordinator replication,
    QueueService queues,
    QueueAuthority queueAuthority,
    PeerDiscovery discovery,
    HistoryPeerClient peerClient,
    SignedFileUrls signedFiles,
    TimeProvider time)
{
    public QueueService Queues { get; } = queues;

    public QueueAuthority QueueAuthority { get; } = queueAuthority;

    public PeerDiscovery Discovery { get; } = discovery;

    public HistoryPeerClient PeerClient { get; } = peerClient;

    public SignedFileUrls SignedFiles { get; } = signedFiles;

    public FunctionEgress Egress { get; } = egress;

    public Databases.DatabaseCatchUp CatchUp { get; } = catchUp;

    public Replication.ReplicationCoordinator Replication { get; } = replication;

    public DocumentEngine Engine { get; } = engine;

    public SystemStore System { get; } = system;

    public MetricsAggregator Metrics { get; } = metrics;

    public ServerConfig Server { get; } = server;

    public FunctionSecrets Secrets { get; } = secrets;

    public FileCatalogStore Catalog { get; } = catalog;

    public FileObjectService Files { get; } = files;

    public ReplicatedBlobSync BlobSync { get; } = blobSync;

    public GuardedFetch Fetch { get; } = fetch;

    public BillingStore Billing { get; } = billing;

    public PlatformEventBus Events { get; } = events;

    public TimeProvider Time { get; } = time;
}

public sealed partial class FunctionHost(
    HostServices services,
    HostContext context,
    Func<NestedCall, CancellationToken, ValueTask<HostCallResult>> nested) : IFunctionHost
{
    public const int MaxDocumentBytes = 2 * 1024 * 1024;

    private readonly List<FunctionLogLine> logs = [];
    private readonly Lock logGate = new();

    public HostContext Context => context;

    public IReadOnlyList<FunctionLogLine> Logs
    {
        get
        {
            lock (logGate)
            {
                return [.. logs];
            }
        }
    }

    public async ValueTask<HostCallResult> CallAsync(string op, ReadOnlyMemory<byte> requestJson, bool synchronous, CancellationToken cancellationToken)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(requestJson, new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (JsonException)
        {
            return HostAnswers.Invalid($"The {op} request is not valid JSON.");
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return HostAnswers.Invalid($"The {op} request must be a JSON object.");
            }

            var started = services.Time.GetTimestamp();
            var startedAt = services.Time.GetUtcNow().ToUnixTimeMilliseconds();
            var request = document.RootElement;
            var answer = await DispatchAsync(op, request, cancellationToken);
            context.Trace(Capability(op), Target(op, request), Outcome(answer), startedAt, (long)services.Time.GetElapsedTime(started).TotalMilliseconds);
            return answer;
        }
    }

    private ValueTask<HostCallResult> DispatchAsync(string op, JsonElement request, CancellationToken cancellationToken)
    {
        if (op is "db.write" or "tx.write" or "tx.enqueue" or "tx.commit" or "files.put" or "files.delete" or "fetch" or "functions.call" or "queue.enqueue")
        {
            context.WriteStarting();
        }

        return Route(op, request, cancellationToken);
    }

    private ValueTask<HostCallResult> Route(string op, JsonElement request, CancellationToken cancellationToken) => op switch
    {
        "db.get" => GetAsync(request, cancellationToken),
        "db.query" => QueryAsync(request, cancellationToken),
        "db.search" => SearchAsync(request, cancellationToken),
        "db.vector" => VectorAsync(request, cancellationToken),
        "db.aggregate" => AggregateAsync(request, cancellationToken),
        "db.write" => WriteAsync(request, cancellationToken),
        "tx.begin" => BeginAsync(request, cancellationToken),
        "tx.get" => TxGetAsync(request, cancellationToken),
        "tx.query" => TxQueryAsync(request, cancellationToken),
        "tx.write" => ValueTask.FromResult(TxWrite(request)),
        "tx.enqueue" => ValueTask.FromResult(TxEnqueue(request)),
        "tx.commit" => CommitAsync(request, cancellationToken),
        "tx.abort" => ValueTask.FromResult(Abort(request)),
        "files.get" => FileGetAsync(request, cancellationToken),
        "files.put" => FilePutAsync(request, cancellationToken),
        "files.delete" => FileDeleteAsync(request, cancellationToken),
        "files.list" => FileListAsync(request, cancellationToken),
        "files.signed-url" => FileSignedUrlAsync(request, cancellationToken),
        "fetch" => FetchAsync(request, cancellationToken),
        "functions.call" => CallFunctionAsync(request, cancellationToken),
        "functions.run-after" => RunAfterAsync(request, cancellationToken),
        "queue.enqueue" => EnqueueAsync(request, cancellationToken),
        "secrets.get" => SecretAsync(request, cancellationToken),
        "batch" => BatchAsync(request, cancellationToken),
        _ => ValueTask.FromResult(HostAnswers.Invalid($"The operation {op} does not exist.")),
    };

    private async ValueTask<HostCallResult> BatchAsync(JsonElement request, CancellationToken cancellationToken)
    {
        if (!request.TryGetProperty("operations", out var operations) || operations.ValueKind != JsonValueKind.Array)
        {
            return HostAnswers.Invalid("batch needs an operations array.");
        }

        var tasks = new List<Task<HostCallResult>>();
        foreach (var operation in operations.EnumerateArray())
        {
            var op = Text(operation, "op") ?? string.Empty;
            if (!operation.TryGetProperty("request", out var inner) || inner.ValueKind != JsonValueKind.Object)
            {
                tasks.Add(Task.FromResult(HostAnswers.Invalid("Each batch operation needs a request object.")));
                continue;
            }

            var copy = inner.Clone();
            tasks.Add(DispatchAsync(op, copy, cancellationToken).AsTask());
        }

        var answers = await Task.WhenAll(tasks);
        return HostAnswers.Write(writer =>
        {
            writer.WriteString("kind", "value");
            writer.WritePropertyName("value");
            writer.WriteStartArray();
            foreach (var answer in answers)
            {
                switch (answer)
                {
                    case HostCallAnswer json:
                        using (var parsed = JsonDocument.Parse(json.Json))
                        {
                            parsed.RootElement.WriteTo(writer);
                        }

                        break;
                    case HostCallRefused refused:
                        writer.WriteStartObject();
                        writer.WriteString("kind", "invalid");
                        writer.WriteString("message", refused.Message);
                        writer.WriteEndObject();
                        break;
                }
            }

            writer.WriteEndArray();
        });
    }

    public void Log(FunctionLogLine line)
    {
        ArgumentNullException.ThrowIfNull(line);
        lock (logGate)
        {
            logs.Add(line with { Message = context.Redact(line.Message) });
        }
    }

    public DateTimeOffset Now() => services.Time.GetUtcNow();

    public void Random(Span<byte> destination) => RandomNumberGenerator.Fill(destination);

    private static string Capability(string op) => op.IndexOf('.', StringComparison.Ordinal) is var dot and > 0 ? op[..dot] : op;

    private static string Target(string op, JsonElement request) => op switch
    {
        "fetch" => Uri.TryCreate(Text(request, "url"), UriKind.Absolute, out var uri) ? uri.Host : "invalid",
        "secrets.get" => Text(request, "name") ?? string.Empty,
        "functions.call" or "functions.run-after" => Text(request, "function") ?? string.Empty,
        "queue.enqueue" or "tx.enqueue" => Text(request, "queue") ?? string.Empty,
        _ when op.StartsWith("files.", StringComparison.Ordinal) => Text(request, "bucket") ?? string.Empty,
        _ when op.StartsWith("db.", StringComparison.Ordinal) => $"{Text(request, "database")}/{Collection(request)}",
        _ => string.Empty,
    };

    private static string? Collection(JsonElement request) =>
        Text(request, "collection") ?? (request.TryGetProperty("write", out var write) && write.ValueKind == JsonValueKind.Object ? Text(write, "collection") : null);

    private static string Outcome(HostCallResult answer) => answer switch
    {
        HostCallAnswer json => KindOf(json.Json.Span),
        HostCallRefused refused => refused.Kind,
    };

    private static string KindOf(ReadOnlySpan<byte> json)
    {
        var reader = new Utf8JsonReader(json);
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.PropertyName && reader.ValueTextEquals("kind") && reader.Read())
            {
                return reader.GetString() ?? "unknown";
            }

            if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray && reader.CurrentDepth > 0)
            {
                reader.Skip();
            }
        }

        return "unknown";
    }

    internal static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal static int? Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;

    internal static long? Long(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;

    private void Meter(string database, string group, Stopwatch watch, long bytesIn, long bytesOut, long rowsRead, long rowsWritten)
    {
        services.Metrics.Record(context.ProjectId, database, group, group, services.Server.Region, 200, (long)watch.Elapsed.TotalMicroseconds, bytesIn, bytesOut, rowsRead, rowsWritten, 1, context.OwnerId);
        if (rowsRead > 0 || rowsWritten == 0)
        {
            context.Read(rowsRead);
        }

        if (rowsWritten > 0)
        {
            context.Wrote(rowsWritten);
        }
    }
}
