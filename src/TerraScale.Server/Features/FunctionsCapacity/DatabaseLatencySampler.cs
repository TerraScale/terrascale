using System.Diagnostics;
using TerraScale.Engine;
using TerraScale.Functions.Capacity;

namespace TerraScale.Server.Features.FunctionsCapacity;

public sealed class DatabaseLatencySampler(DocumentEngine engine, DatabaseLatency latency) : IHostedService
{
    private static readonly double MillisecondsPerTick = 1000.0 / Stopwatch.Frequency;
    private Action<EngineOperation, long>? previousObserver;
    private Action<EngineOperation, long>? chainedObserver;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var previous = engine.OperationObserver;
        Action<EngineOperation, long> chained = (operation, elapsedTicks) =>
        {
            latency.Record(
                operation switch
                {
                    EngineOperation.Read => DatabaseOperation.Read,
                    EngineOperation.Write => DatabaseOperation.Write,
                    _ => throw new ArgumentOutOfRangeException(nameof(operation)),
                },
                elapsedTicks * MillisecondsPerTick);
            previous?.Invoke(operation, elapsedTicks);
        };
        previousObserver = previous;
        chainedObserver = chained;
        engine.OperationObserver = chained;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (ReferenceEquals(engine.OperationObserver, chainedObserver))
        {
            engine.OperationObserver = previousObserver;
        }

        chainedObserver = null;
        previousObserver = null;
        return Task.CompletedTask;
    }
}
