using System.Globalization;
using System.Threading.Channels;
using TerraScale.Engine;
using TerraScale.Engine.Replication;

namespace TerraScale.Server.Infrastructure;

public sealed partial class DefaultIndexWorker(
    DocumentEngine engine,
    TimeSpan startDelay,
    long maxRows,
    TimeProvider timeProvider,
    ILogger<DefaultIndexWorker> logger) : BackgroundService
{
    public const string StartDelayVariable = "TS_DEFAULT_INDEX_START_DELAY_SECONDS";

    public const int DefaultStartDelaySeconds = 30;

    public const string MaxRowsVariable = "TS_DEFAULT_INDEX_MAX_ROWS";

    public const long DefaultMaxRows = 1_000_000;

    private static readonly TimeSpan StepPause = TimeSpan.FromMilliseconds(250);

    private static readonly TimeSpan BusyPause = TimeSpan.FromMilliseconds(100);

    private readonly Channel<string> _queue = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Lock _pendingLock = new();
    private readonly HashSet<string> _pending = new(StringComparer.Ordinal);
    private IDisposable[] _subscriptions = [];

    public static TimeSpan ReadStartDelay() =>
        int.TryParse(Environment.GetEnvironmentVariable(StartDelayVariable), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) && seconds >= 0
            ? TimeSpan.FromSeconds(seconds)
            : TimeSpan.FromSeconds(DefaultStartDelaySeconds);

    public static long ReadMaxRows() =>
        long.TryParse(Environment.GetEnvironmentVariable(MaxRowsVariable), NumberStyles.Integer, CultureInfo.InvariantCulture, out var rows) && rows >= 0
            ? rows
            : DefaultMaxRows;

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _subscriptions =
        [
            engine.AddDatabaseOpenedListener(opened => Enqueue(opened.DatabaseKey)),
            engine.AddLocalCommitListener(OnCommitted),
            engine.AddRemoteApplyListener(OnCommitted),
        ];
        foreach (var (databaseKey, _, _) in engine.ListHotDatabases())
        {
            Enqueue(databaseKey);
        }

        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        DisposeSubscriptions();
        await base.StopAsync(cancellationToken);
    }

    public override void Dispose()
    {
        DisposeSubscriptions();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(startDelay, timeProvider, stoppingToken);
            while (await _queue.Reader.WaitToReadAsync(stoppingToken))
            {
                while (_queue.Reader.TryRead(out var databaseKey))
                {
                    lock (_pendingLock)
                    {
                        _pending.Remove(databaseKey);
                    }

                    if (!await ReconcileAsync(databaseKey, stoppingToken))
                    {
                        Enqueue(databaseKey);
                        await Task.Delay(BusyPause, timeProvider, stoppingToken);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async ValueTask<bool> ReconcileAsync(string databaseKey, CancellationToken cancellationToken)
    {
        while (true)
        {
            DefaultIndexStepOutcome step;
            try
            {
                step = await engine.StepDefaultIndexesAsync(databaseKey, maxRows, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
            {
                LogStepCrashed(logger, databaseKey, exception);
                return true;
            }

            var next = step switch
            {
                DefaultIndexBuilt built => Built(built),
                DefaultIndexDropped dropped => Dropped(dropped),
                DefaultIndexesInPlace done => InPlace(done),
                DefaultIndexDatabaseCold => Finished.Done,
                DefaultIndexGateBusy => Finished.Busy,
                StorageFailure failure => Failed(databaseKey, failure),
            };
            if (next != Finished.Continue)
            {
                return next == Finished.Done;
            }

            await Task.Delay(StepPause, timeProvider, cancellationToken);
        }
    }

    private Finished Built(DefaultIndexBuilt built)
    {
        LogBuilt(logger, built.IndexName, built.DatabaseKey, (long)built.GateHeld.TotalMilliseconds);
        return Finished.Continue;
    }

    private Finished Dropped(DefaultIndexDropped dropped)
    {
        LogDropped(logger, dropped.IndexName, dropped.DatabaseKey, (long)dropped.GateHeld.TotalMilliseconds);
        return Finished.Continue;
    }

    private Finished InPlace(DefaultIndexesInPlace done)
    {
        if (done.DeferredOversized.Count > 0)
        {
            LogDeferred(logger, done.DatabaseKey, string.Join(", ", done.DeferredOversized), maxRows);
        }

        return Finished.Done;
    }

    private Finished Failed(string databaseKey, StorageFailure failure)
    {
        LogStepFailed(logger, databaseKey, failure.Detail);
        return Finished.Done;
    }

    private void OnCommitted(CommittedOpBatch batch)
    {
        for (var i = 0; i < batch.Entries.Count; i++)
        {
            if (batch.Entries[i].Kind is OpLogKinds.CollectionAddField or OpLogKinds.IndexCreate or OpLogKinds.IndexDrop)
            {
                Enqueue(batch.DatabaseKey);
                return;
            }
        }
    }

    private void Enqueue(string databaseKey)
    {
        lock (_pendingLock)
        {
            if (!_pending.Add(databaseKey))
            {
                return;
            }
        }

        _queue.Writer.TryWrite(databaseKey);
    }

    private void DisposeSubscriptions()
    {
        var subscriptions = Interlocked.Exchange(ref _subscriptions, []);
        foreach (var subscription in subscriptions)
        {
            subscription.Dispose();
        }
    }

    private enum Finished
    {
        Continue,
        Done,
        Busy,
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Built default index {IndexName} on database {DatabaseKey}; write gate held {HeldMs} ms")]
    private static partial void LogBuilt(ILogger logger, string indexName, string databaseKey, long heldMs);

    [LoggerMessage(Level = LogLevel.Information, Message = "Dropped redundant default index {IndexName} on database {DatabaseKey}; write gate held {HeldMs} ms")]
    private static partial void LogDropped(ILogger logger, string indexName, string databaseKey, long heldMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Default indexes {IndexNames} on database {DatabaseKey} are not built in the background because their collections exceed " + MaxRowsVariable + "={MaxRows} rows")]
    private static partial void LogDeferred(ILogger logger, string databaseKey, string indexNames, long maxRows);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Default index step failed on database {DatabaseKey}: {Detail}")]
    private static partial void LogStepFailed(ILogger logger, string databaseKey, string detail);

    [LoggerMessage(Level = LogLevel.Error, Message = "Default index step crashed on database {DatabaseKey}")]
    private static partial void LogStepCrashed(ILogger logger, string databaseKey, Exception exception);
}
