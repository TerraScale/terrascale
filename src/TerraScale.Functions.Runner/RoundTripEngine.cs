using System.Text;
using System.Text.Json;
using TerraScale.Functions.Runtime;

namespace TerraScale.Functions.Runner;

internal sealed class RoundTripEngine(FunctionLanguage language) : IFunctionEngine
{
    private static readonly string[] Handlers = ["roundTrip", "whoami", "spin", "sleep", "grow", "fail", "reject", "restart", "restartLater", "host"];
    private const int MaxHostCalls = 32;

    public FunctionLanguage Language => language;

    public string? RestartReason { get; private set; }

    public FunctionEngineDescription Describe() => new(4, "not mapped", "process memory", false, "round-trip test engine");

    public void Dispose()
    {
    }

    public ValueTask<FunctionPrepareOutcome> PrepareAsync(FunctionArtifact artifact, string projectId, FunctionBudget budget, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        var manifest = JsonSerializer.SerializeToUtf8Bytes(new
        {
            handlers = Handlers.Select(static name => new { name, trigger = "call" }),
            sdkVersion = "test",
        });
        return ValueTask.FromResult<FunctionPrepareOutcome>(new Prepared(artifact.Sha256, artifact.Parts.Sum(static part => (long)part.Bytes.Length), manifest));
    }

    public async ValueTask<FunctionRunOutcome> RunAsync(PreparedFunction prepared, FunctionInvocation invocation, IFunctionHost host, FunctionBudget budget, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(budget);
        var started = TimeProvider.System.GetUtcNow();
        switch (invocation.Export)
        {
            case "roundTrip":
                host.Log(new FunctionLogLine(host.Now(), "info", "round trip", null));
                var request = invocation.Event is CallEvent call ? call.ArgsJson : "{}"u8.ToArray();
                var answer = await host.CallAsync("db.get", request, false, cancellationToken).ConfigureAwait(false);
                var text = answer switch
                {
                    HostCallAnswer value => Encoding.UTF8.GetString(value.Json.Span),
                    HostCallRefused refused => JsonSerializer.Serialize(new { refused = refused.Kind }),
                };
                return Completed($"{{\"answer\":{text},\"pid\":{Environment.ProcessId}}}", started);
            case "whoami":
                return Completed($"{{\"pid\":{Environment.ProcessId}}}", started);
            case "spin":
                var spins = 0L;
                while (!cancellationToken.IsCancellationRequested)
                {
                    spins++;
                }

                return Completed($"{{\"spins\":{spins}}}", started);
            case "sleep":
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                return Completed("null", started);
            case "grow":
                var hoard = new List<byte[]>();
                while (!cancellationToken.IsCancellationRequested)
                {
                    var block = new byte[1024 * 1024];
                    Array.Fill(block, (byte)1);
                    hoard.Add(block);
                }

                return Completed(hoard.Count.ToString(System.Globalization.CultureInfo.InvariantCulture), started);
            case "fail":
                return new FunctionFailed(new UserCodeError("Error", "failed on purpose", [new FunctionStackFrame("fail", new FunctionSourceLocation("test.ts", 3, 9), true)]), Usage(started), []);
            case "restart":
                RestartReason = "the round-trip engine was asked to restart";
                return Completed($"{{\"pid\":{Environment.ProcessId}}}", started);
            case "restartLater":
                _ = Task.Delay(TimeSpan.FromMilliseconds(300), CancellationToken.None).ContinueWith(_ => RestartReason = "the round-trip engine asked to restart while idle", TaskScheduler.Default);
                return Completed($"{{\"pid\":{Environment.ProcessId}}}", started);
            case "host":
                return await HostAsync(invocation, host, started, cancellationToken).ConfigureAwait(false);
            case "reject":
                return new FunctionRejected("out_of_stock", "rejected on purpose", 409, Usage(started), []);
            default:
                return new FunctionFailed(new UserCodeError("TypeError", $"handler {invocation.Export} is not exported", []), Usage(started), []);
        }
    }

    private static async ValueTask<FunctionRunOutcome> HostAsync(FunctionInvocation invocation, IFunctionHost host, DateTimeOffset started, CancellationToken cancellationToken)
    {
        using var document = JsonDocument.Parse(invocation.Event is CallEvent call ? call.ArgsJson : "{}"u8.ToArray());
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("log", out var log) && log.ValueKind == JsonValueKind.String)
        {
            host.Log(new FunctionLogLine(host.Now(), "info", log.GetString() ?? string.Empty, null));
        }

        var calls = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("calls", out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().ToList() : [];
        if (calls.Count > MaxHostCalls)
        {
            return new FunctionRejected("too_many_calls", $"the host handler makes at most {MaxHostCalls} calls", 400, Usage(started), []);
        }

        var answers = new List<string>();
        foreach (var item in calls)
        {
            var op = item.TryGetProperty("op", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() ?? string.Empty : string.Empty;
            var request = item.TryGetProperty("request", out var body) ? Encoding.UTF8.GetBytes(body.GetRawText()) : "{}"u8.ToArray();
            var synchronous = item.TryGetProperty("synchronous", out var flag) && flag.ValueKind == JsonValueKind.True;
            var answer = await host.CallAsync(op, request, synchronous, cancellationToken).ConfigureAwait(false);
            answers.Add(answer switch
            {
                HostCallAnswer value => value.Json.Length == 0 ? "null" : Encoding.UTF8.GetString(value.Json.Span),
                HostCallRefused refused => JsonSerializer.Serialize(new { refused = refused.Kind, message = refused.Message, limitExceeded = refused.LimitExceeded }),
            });
        }

        return Completed("{\"answers\":[" + string.Join(',', answers) + "]}", started);
    }

    private static FunctionCompleted Completed(string json, DateTimeOffset started) =>
        new(Encoding.UTF8.GetBytes(json), null, Usage(started), []);

    private static FunctionUsage Usage(DateTimeOffset started) =>
        new(TimeProvider.System.GetUtcNow() - started, TimeSpan.Zero, null, 0, 0, 0, 0, 0);

    private sealed class Prepared(string sha256, long bytes, byte[] manifest) : PreparedFunction
    {
        public override string Sha256 => sha256;

        public override long ApproximateBytes => bytes;

        public override IReadOnlyList<string> Exports => Handlers;

        public override ReadOnlyMemory<byte> ManifestJson => manifest;

        protected override void Dispose(bool disposing)
        {
        }
    }
}
