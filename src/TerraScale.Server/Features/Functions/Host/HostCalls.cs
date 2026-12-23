using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Functions.Runtime;
using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Functions.Host;

public sealed partial class FunctionHost
{
    public const string QueueCollection = "queue_messages";
    public const string QueueScanIndex = "queue_scan";
    public const int QueueMaxAttempts = 5;
    public static readonly IReadOnlyList<string> QueueScanFields = ["tenant", "queue", "state", "visible_at"];

    private async ValueTask<HostCallResult> SecretAsync(JsonElement request, CancellationToken cancellationToken)
    {
        var name = Text(request, "name");
        if (!FunctionNames.IsSecret(name))
        {
            return HostAnswers.Invalid("Secret names match ^[A-Z_][A-Z0-9_]{0,63}$.");
        }

        if (!context.Version.Secrets.Contains(name!, StringComparer.Ordinal))
        {
            return HostAnswers.Denied("secret", name!, $"The secret {name} is not listed in this version's manifest, so the function cannot read it.");
        }

        var outcome = await services.Secrets.ReadAsync(context.ProjectId, context.Environment.Name, name!, cancellationToken);
        switch (outcome)
        {
            case SecretValue secret:
                context.Remember(name!, secret.Value);
                return HostAnswers.Value("value", secret.Value);
            case StoreMissing:
                return HostAnswers.NotFound();
            case StoreFailed:
                return HostAnswers.Unavailable("Secrets could not be read right now.");
        }

        return HostAnswers.Unavailable("Secrets did not answer.");
    }

    private async ValueTask<HostCallResult> CallFunctionAsync(JsonElement request, CancellationToken cancellationToken)
    {
        var target = Text(request, "function");
        var handler = Text(request, "handler");
        if (target is not null && handler is null && target.IndexOf('.', StringComparison.Ordinal) is var dot and > 0)
        {
            handler = target[(dot + 1)..];
            target = target[..dot];
        }

        if (!FunctionNames.IsFunction(target) || (handler is not null && !FunctionNames.IsHandler(handler)))
        {
            return HostAnswers.Invalid("functions.call needs a function name, optionally as name.handler.");
        }

        if (context.Grant("function", target!) is null)
        {
            return HostAnswers.Denied("function", target!, $"This function has no grant to call the function {target}. An Admin can add it in the function settings.");
        }

        if (context.CallDepth + 1 >= HostContext.MaxCallDepth)
        {
            return HostAnswers.Invalid($"Function calls can nest at most {HostContext.MaxCallDepth} deep.");
        }

        var args = request.TryGetProperty("args", out var value) ? value.Clone() : JsonElement.Parse("null");
        return await nested(new NestedCall(target!, handler, args), cancellationToken);
    }

    private static ValueTask<HostCallResult> RunAfterAsync(JsonElement request, CancellationToken cancellationToken) =>
        ValueTask.FromResult(HostAnswers.Invalid("functions.runAfter needs background jobs, which this server does not run yet."));

    private async ValueTask<HostCallResult> EnqueueAsync(JsonElement request, CancellationToken cancellationToken)
    {
        var address = Text(request, "queue");
        var parts = address?.Split('/') ?? [];
        var (logical, collection, queue) = parts switch
        {
            [var database, var name] => (database, QueueCollection, name),
            [var database, var store, var name] => (database, store, name),
            _ => (string.Empty, string.Empty, string.Empty),
        };
        if (!Identifiers.IsValidName(logical) || !Identifiers.IsValidName(collection) || !ValidQueueName(queue))
        {
            return HostAnswers.Invalid("queue.enqueue needs a queue as database/name or database/collection/name.");
        }

        if (!context.CanWrite("queue", $"{logical}/{collection}"))
        {
            return HostAnswers.Denied("queue", $"{logical}/{collection}", $"This function has no grant for the queue collection {logical}/{collection}. An Admin can add it in the function settings.");
        }

        var key = Text(request, "key");
        if (key is not null && (key.Length is 0 or > 512 || key.Contains('\n', StringComparison.Ordinal) || key.Contains('\0', StringComparison.Ordinal)))
        {
            return HostAnswers.Invalid("A queue key is 1 to 512 characters without newlines.");
        }

        var resolved = await ResolveAsync(Database(logical), true, cancellationToken, granted: true);
        if (resolved is not ResolvedDatabase db)
        {
            return HostCallRefusal.Of(resolved);
        }

        var now = services.Time.GetUtcNow().ToUnixTimeMilliseconds();
        var delay = Math.Clamp(Long(request, "delayMs") ?? 0, 0, (long)TimeSpan.FromDays(30).TotalMilliseconds);
        var record = new JsonObject
        {
            ["format"] = 1,
            ["tenant"] = string.Empty,
            ["queue"] = queue,
            ["key"] = key,
            ["state"] = "ready",
            ["payload"] = request.TryGetProperty("payload", out var payload) ? JsonNode.Parse(payload.GetRawText()) : null,
            ["attempts"] = 0,
            ["max_attempts"] = QueueMaxAttempts,
            ["enqueued_at"] = now,
            ["visible_at"] = now + delay,
        };
        var id = key is null ? null : QueueId(queue, key);
        if (context.DryRun)
        {
            context.Discarded();
            return HostAnswers.Write(writer =>
            {
                writer.WriteString("kind", "ok");
                writer.WriteStartObject("value");
                writer.WriteString("id", id ?? Ulid.NewUlid(services.Time.GetUtcNow()).ToString());
                writer.WriteEndObject();
            });
        }

        var body = JsonSerializer.SerializeToElement(record, ServerJson.Options);
        var watch = Stopwatch.StartNew();
        var written = await InsertQueuedAsync(db, collection, body, id, cancellationToken);

        Meter(db.Name, EndpointGroups.Documents, watch, body.GetRawText().Length, 0, 0, 1);
        return written switch
        {
            StoredDocument document => HostAnswers.Write(writer =>
            {
                writer.WriteString("kind", "ok");
                writer.WriteStartObject("value");
                writer.WriteString("id", document.Id);
                writer.WriteEndObject();
            }),
            UniqueConstraintFailure => HostAnswers.Duplicate(),
            CollectionNotFound missing => HostAnswers.Engine(missing),
            DocumentNotFound => HostAnswers.Unavailable("The queue message could not be stored."),
            EngineValidationFailure invalid => HostAnswers.Engine(invalid),
            ForeignKeyFailure foreign => HostAnswers.Engine(foreign),
            StorageFailure failure => HostAnswers.Engine(failure),
        };
    }

    private async ValueTask<WriteDocumentOutcome> InsertQueuedAsync(ResolvedDatabase db, string collection, JsonElement body, string? id, CancellationToken cancellationToken)
    {
        var first = await services.Engine.InsertDocumentAsync(db.EngineKey, collection, body, id, cancellationToken);
        var created = first switch
        {
            CollectionNotFound => await EnsureQueueAsync(db, collection, cancellationToken),
            StoredDocument or DocumentNotFound or EngineValidationFailure or UniqueConstraintFailure or ForeignKeyFailure or StorageFailure => false,
        };
        return created ? await services.Engine.InsertDocumentAsync(db.EngineKey, collection, body, id, cancellationToken) : first;
    }

    private static JsonElement Database(string logical) =>
        JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["database"] = logical });

    private async ValueTask<bool> EnsureQueueAsync(ResolvedDatabase db, string collection, CancellationToken cancellationToken)
    {
        var created = await services.Engine.CreateCollectionAsync(
            db.EngineKey,
            new CreateCollectionRequest(collection, CollectionMode.Schemaless, null, [new IndexDefinition(QueueScanIndex, QueueScanFields)]),
            cancellationToken);
        return created is not (EngineValidationFailure or StorageFailure);
    }

    private static bool ValidQueueName(string name) =>
        name.Length is >= 1 and <= 128 && name.All(static c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or ':');

    private static string QueueId(string queue, string key)
    {
        Span<byte> hash = stackalloc byte[32];
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"\n{queue}\n{key}"), hash);
        return string.Concat("q", Convert.ToHexStringLower(hash[..20]));
    }
}
