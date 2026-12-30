using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using TerraScale.Functions.Protocol;
using TerraScale.Functions.Runtime;

namespace TerraScale.Functions.Host;

public sealed class FunctionHostGate : IFunctionHost, IDisposable
{
    public const int MaxBatchOperations = 32;

    private static readonly HashSet<string> Operations =
    [
        "db.get", "db.query", "db.search", "db.vector", "db.aggregate", "db.write",
        "tx.begin", "tx.get", "tx.query", "tx.write", "tx.enqueue", "tx.commit", "tx.abort",
        "files.get", "files.put", "files.delete", "files.list", "files.signed-url",
        "fetch", "functions.call", "functions.run-after", "queue.enqueue", "secrets.get", "batch",
    ];

    private static readonly HashSet<string> SynchronousOperations = ["secrets.get", "tx.write", "tx.enqueue", "tx.abort"];

    private static readonly HashSet<string> BatchableOperations =
    [
        "db.get", "db.query", "db.search", "db.vector", "db.aggregate", "files.get", "files.list", "fetch",
    ];

    private readonly IFunctionHost inner;
    private readonly FunctionBudget budget;
    private readonly SemaphoreSlim concurrency;
    private readonly ConcurrentQueue<FunctionLogLine> logs = new();
    private int hostCalls;
    private int logLines;
    private long logBytes;

    public FunctionHostGate(IFunctionHost inner, FunctionBudget budget, int engineMaxConcurrentHostCalls)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(budget);
        this.inner = inner;
        this.budget = budget;
        var limit = Math.Max(1, Math.Min(budget.MaxConcurrentHostCalls, engineMaxConcurrentHostCalls));
        concurrency = new SemaphoreSlim(limit, limit);
    }

    public int HostCalls => Volatile.Read(ref hostCalls);

    public long LogBytes => Interlocked.Read(ref logBytes);

    public IReadOnlyList<FunctionLogLine> Logs => [.. logs];

    public void Dispose() => concurrency.Dispose();

    public async ValueTask<HostCallResult> CallAsync(string op, ReadOnlyMemory<byte> requestJson, bool synchronous, CancellationToken cancellationToken)
    {
        if (!Operations.Contains(op))
        {
            return new HostCallRefused(false, "unknown_operation", $"the operation {op} does not exist");
        }

        if (synchronous && !SynchronousOperations.Contains(op))
        {
            return new HostCallRefused(false, "not_synchronous", $"the operation {op} must be awaited");
        }

        if (requestJson.Length > FrameLimits.MaxMessageBytes)
        {
            return new HostCallRefused(false, "request_too_large", $"the request of {requestJson.Length} bytes is too large");
        }

        var cost = 1;
        if (op == "batch")
        {
            switch (BatchSize(requestJson.Span))
            {
                case BatchCount count:
                    cost = count.Operations;
                    break;
                case HostCallRefused refused:
                    return refused;
            }
        }

        var used = Interlocked.Add(ref hostCalls, cost);
        if (used > budget.MaxHostCalls)
        {
            return new HostCallRefused(true, "host_calls", $"the function made more than {budget.MaxHostCalls} host calls");
        }

        await concurrency.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await inner.CallAsync(op, requestJson, synchronous, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _ = concurrency.Release();
        }
    }

    public void Log(FunctionLogLine line)
    {
        ArgumentNullException.ThrowIfNull(line);
        if (Interlocked.Increment(ref logLines) > budget.MaxLogLines)
        {
            return;
        }

        var message = line.Message;
        if (Encoding.UTF8.GetByteCount(message) > budget.MaxLogLineBytes)
        {
            message = Truncate(message, budget.MaxLogLineBytes);
        }

        var level = line.Level is "debug" or "info" or "warn" or "error" ? line.Level : "info";
        var accepted = line with { Level = level, Message = message };
        _ = Interlocked.Add(ref logBytes, Encoding.UTF8.GetByteCount(message));
        logs.Enqueue(accepted);
        inner.Log(accepted);
    }

    public DateTimeOffset Now() => inner.Now();

    public void Random(Span<byte> destination) => inner.Random(destination);

    private static string Truncate(string message, int maxBytes)
    {
        var length = Math.Min(message.Length, maxBytes);
        while (length > 0 && Encoding.UTF8.GetByteCount(message.AsSpan(0, length)) > maxBytes)
        {
            length--;
        }

        if (length > 0 && char.IsHighSurrogate(message[length - 1]))
        {
            length--;
        }

        return message[..length];
    }

    private static BatchRead BatchSize(ReadOnlySpan<byte> json)
    {
        try
        {
            var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = 32 });
            using var document = JsonDocument.ParseValue(ref reader);
            if (!document.RootElement.TryGetProperty("operations", out var operations) || operations.ValueKind != JsonValueKind.Array)
            {
                return new HostCallRefused(false, "invalid", "batch needs an operations array");
            }

            var count = operations.GetArrayLength();
            if (count is 0 or > MaxBatchOperations)
            {
                return new HostCallRefused(false, "invalid", $"batch takes 1 to {MaxBatchOperations} operations");
            }

            foreach (var operation in operations.EnumerateArray())
            {
                var name = operation.TryGetProperty("op", out var value) ? value.GetString() : null;
                if (name is null || !BatchableOperations.Contains(name))
                {
                    return new HostCallRefused(false, "invalid", $"the operation {name ?? "(missing)"} cannot run in a batch");
                }
            }

            return new BatchCount(count);
        }
        catch (JsonException error)
        {
            return new HostCallRefused(false, "invalid", "batch request is not valid JSON: " + error.Message);
        }
    }

    private sealed record BatchCount(int Operations);

    private readonly union BatchRead(BatchCount, HostCallRefused);
}
