using System.Diagnostics;
using TerraScale.Engine;
using TerraScale.Functions.Capacity;

namespace TerraScale.Server.Features.FunctionsCapacity;

public sealed class DatabaseLatencySampler(DocumentEngine engine, DatabaseLatency latency) : IHostedService
{
    private static readonly double MillisecondsPerTick = 1000.0 / Stopwatch.Frequency;
    private readonly Action<EngineOperation, long> observer = (operation, elapsedTicks) => latency.Record(
        operation switch
        {
            EngineOperation.Read => DatabaseOperation.Read,
            EngineOperation.Write => DatabaseOperation.Write,
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        },
        elapsedTicks * MillisecondsPerTick);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        engine.OperationObserver = observer;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (ReferenceEquals(engine.OperationObserver, observer))
        {
            engine.OperationObserver = null;
        }

        return Task.CompletedTask;
    }
}
