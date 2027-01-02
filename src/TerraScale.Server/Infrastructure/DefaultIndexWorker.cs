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

    private const long MinRowsForHoldRate = 100_000;

    private const int EvictedIdsPerLine = 50;

    private static readonly IReadOnlySet<DeclaredIndexKey> NothingBlocked = new HashSet<DeclaredIndexKey>();

    private static readonly TimeSpan StepPause = TimeSpan.FromMilliseconds(250);

    private static readonly TimeSpan BusyPause = TimeSpan.FromMilliseconds(100);

    private static readonly TimeSpan[] RetrySchedule = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30)];

    private readonly Channel<string> _databasesToIndex = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Lock _stateLock = new();
    private readonly HashSet<string> _pending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _failedAttempts = new(StringComparer.Ordinal);
    private readonly HashSet<string> _deferralLogged = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unrepairableLogged = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<DeclaredIndexKey, HashSet<string>>> _blocked = new(StringComparer.Ordinal);
    private readonly IdleTurns _idle = new(timeProvider);
    private double _holdMsPerMillionRows;
    private IDisposable[] _subscriptions = [];

    private readonly record struct NextStep;

    private readonly record struct Reconciled;

    private readonly record struct GateTaken;

    private readonly record struct StepFailed(string Detail);

    private readonly union StepVerdict(NextStep, Reconciled, GateTaken, StepFailed);

    private readonly union ReconcileEnd(Reconciled, GateTaken, StepFailed);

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
            engine.AddDatabaseDeletedListener(deleted => ForgetDatabase(deleted.DatabaseKey)),
            engine.AddLocalCommitListener(OnCommitted),
            engine.AddRemoteApplyListener(OnCommitted),
            engine.AddCreatedAtIndexRequestedListener(Enqueue),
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
            while (await _databasesToIndex.Reader.WaitToReadAsync(stoppingToken))
            {
                while (_databasesToIndex.Reader.TryRead(out var databaseKey))
                {
                    await _idle.WaitAsync(stoppingToken);
                    var pause = await TurnAsync(databaseKey, stoppingToken);
                    await Task.Delay(pause, timeProvider, stoppingToken);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async ValueTask<TimeSpan> TurnAsync(string databaseKey, CancellationToken stoppingToken)
    {
        lock (_stateLock)
        {
            _pending.Remove(databaseKey);
        }

        if (!engine.DatabaseExists(databaseKey))
        {
            return Succeeded(databaseKey);
        }

        try
        {
            return await ReconcileAsync(databaseKey, stoppingToken) switch
            {
                Reconciled => Succeeded(databaseKey),
                GateTaken => Requeue(databaseKey),
                StepFailed failed => ScheduleRetry(databaseKey, failed, stoppingToken),
            };
        }
        catch (Exception exception) when (exception is not OutOfMemoryException && !(exception is OperationCanceledException && stoppingToken.IsCancellationRequested))
        {
            LogStepCrashed(logger, databaseKey, exception);
            return ScheduleRetry(databaseKey, new StepFailed(exception.Message), stoppingToken);
        }
    }

    private async ValueTask<ReconcileEnd> ReconcileAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var step = await engine.StepDefaultIndexesAsync(databaseKey, maxRows, BlockedFor(databaseKey), cancellationToken);
        var verdict = step switch
        {
            DeclaredIndexRepaired repaired => Repaired(repaired),
            DeclaredIndexBlocked blocked => Blocked(blocked),
            DefaultIndexBuilt built => Built(built),
            DefaultIndexDropped dropped => Dropped(dropped),
            DefaultIndexesInPlace done => InPlace(done),
            DefaultIndexDatabaseCold => new Reconciled(),
            DefaultIndexGateBusy => new GateTaken(),
            StorageFailure failure => new StepFailed(failure.Detail),
        };
        return verdict switch
        {
            NextStep => await PauseThenReconcileAsync(databaseKey, cancellationToken),
            Reconciled reconciled => reconciled,
            GateTaken busy => busy,
            StepFailed failed => failed,
        };
    }

    private async ValueTask<ReconcileEnd> PauseThenReconcileAsync(string databaseKey, CancellationToken cancellationToken)
    {
        await Task.Delay(StepPause, timeProvider, cancellationToken);
        return await ReconcileAsync(databaseKey, cancellationToken);
    }

    private StepVerdict Repaired(DeclaredIndexRepaired repaired)
    {
        var heldMs = repaired.GateHeld.TotalMilliseconds;
        if (repaired.Evicted.Count == 0)
        {
            NoteHoldRate(repaired.RowsScanned, heldMs);
        }

        var items = new List<string>();
        foreach (var evicted in repaired.Evicted)
        {
            items.Add(evicted.Id);
            foreach (var child in evicted.CascadedChildren)
            {
                items.Add(string.Create(CultureInfo.InvariantCulture, $"{child} (cascaded from {evicted.Id})"));
            }
        }

        var parts = (items.Count + EvictedIdsPerLine - 1) / EvictedIdsPerLine;
        var part = 0;
        foreach (var ids in items.Chunk(EvictedIdsPerLine))
        {
            LogDeclaredEvicted(logger, repaired.IndexName, repaired.Collection, repaired.DatabaseKey, ++part, parts, string.Join(", ", ids));
        }

        LogDeclaredRepaired(logger, repaired.IndexName, repaired.Collection, repaired.DatabaseKey, repaired.RowsScanned, (long)heldMs, repaired.Evicted.Count, repaired.Reinstated, repaired.RowsAfter);
        return new NextStep();
    }

    private StepVerdict Blocked(DeclaredIndexBlocked blocked)
    {
        lock (_stateLock)
        {
            if (!_blocked.TryGetValue(blocked.DatabaseKey, out var entries))
            {
                entries = [];
                _blocked[blocked.DatabaseKey] = entries;
            }

            entries[new DeclaredIndexKey(blocked.Collection, blocked.IndexName)] = new HashSet<string>(blocked.RetryOnCollections, StringComparer.Ordinal);
        }

        LogDeclaredBlocked(logger, blocked.IndexName, blocked.Collection, blocked.DatabaseKey, string.Join(", ", blocked.RetryOnCollections), blocked.Reason);
        return new NextStep();
    }

    private IReadOnlySet<DeclaredIndexKey> BlockedFor(string databaseKey)
    {
        lock (_stateLock)
        {
            return _blocked.TryGetValue(databaseKey, out var entries) && entries.Count > 0
                ? new HashSet<DeclaredIndexKey>(entries.Keys)
                : NothingBlocked;
        }
    }

    private StepVerdict Built(DefaultIndexBuilt built)
    {
        var heldMs = built.GateHeld.TotalMilliseconds;
        NoteHoldRate(built.Rows, heldMs);
        LogBuilt(logger, built.IndexName, built.DatabaseKey, built.Rows, (long)heldMs);
        return new NextStep();
    }

    private void NoteHoldRate(long rows, double heldMs)
    {
        if (rows < MinRowsForHoldRate)
        {
            return;
        }

        var rate = heldMs * 1_000_000d / rows;
        lock (_stateLock)
        {
            _holdMsPerMillionRows = Math.Max(_holdMsPerMillionRows, rate);
        }
    }

    private StepVerdict Dropped(DefaultIndexDropped dropped)
    {
        LogDropped(logger, dropped.IndexName, dropped.DatabaseKey, (long)dropped.GateHeld.TotalMilliseconds);
        return new NextStep();
    }

    private StepVerdict InPlace(DefaultIndexesInPlace done)
    {
        foreach (var refused in done.Unrepairable)
        {
            bool first;
            lock (_stateLock)
            {
                first = _unrepairableLogged.Add(string.Join('\n', done.DatabaseKey, refused.Collection, refused.IndexName));
            }

            if (first)
            {
                LogDeclaredUnrepairable(logger, refused.IndexName, refused.Collection, done.DatabaseKey, refused.Reason);
            }
        }

        if (done.Deferred.Count == 0)
        {
            return new Reconciled();
        }

        double rate;
        lock (_stateLock)
        {
            if (!_deferralLogged.Add(done.DatabaseKey))
            {
                return new Reconciled();
            }

            rate = _holdMsPerMillionRows;
        }

        var largest = done.Deferred.Max(static d => d.Rows);
        var indexes = string.Join(", ", done.Deferred.Select(static d => string.Create(CultureInfo.InvariantCulture, $"{d.IndexName} ({d.Rows} rows)")));
        var expected = rate > 0
            ? string.Create(CultureInfo.InvariantCulture, $"about {(long)(rate * largest / 1_000_000d)} ms per index at the {(long)rate} ms per million rows measured on this node")
            : "not measured yet on this node";
        LogDeferred(logger, done.DatabaseKey, indexes, maxRows, expected, largest);
        return new Reconciled();
    }

    private TimeSpan Succeeded(string databaseKey)
    {
        lock (_stateLock)
        {
            _failedAttempts.Remove(databaseKey);
        }

        return TimeSpan.Zero;
    }

    private TimeSpan Requeue(string databaseKey)
    {
        Enqueue(databaseKey);
        return BusyPause;
    }

    private TimeSpan ScheduleRetry(string databaseKey, StepFailed failed, CancellationToken stoppingToken)
    {
        if (!engine.DatabaseExists(databaseKey))
        {
            return TimeSpan.Zero;
        }

        int attempt;
        lock (_stateLock)
        {
            attempt = _failedAttempts.GetValueOrDefault(databaseKey) + 1;
            if (attempt > RetrySchedule.Length)
            {
                _failedAttempts.Remove(databaseKey);
            }
            else
            {
                _failedAttempts[databaseKey] = attempt;
            }
        }

        if (attempt > RetrySchedule.Length)
        {
            LogRetriesExhausted(logger, databaseKey, RetrySchedule.Length, failed.Detail);
            return TimeSpan.Zero;
        }

        var delay = RetrySchedule[attempt - 1];
        LogStepFailed(logger, databaseKey, attempt, RetrySchedule.Length, (long)delay.TotalMinutes, failed.Detail);
        _ = RetryLaterAsync(databaseKey, attempt, delay, stoppingToken);
        return TimeSpan.Zero;
    }

    private async Task RetryLaterAsync(string databaseKey, int attempt, TimeSpan delay, CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(delay, timeProvider, stoppingToken);
            lock (_stateLock)
            {
                if (!_failedAttempts.TryGetValue(databaseKey, out var current) || current != attempt)
                {
                    return;
                }
            }

            if (!engine.DatabaseExists(databaseKey))
            {
                return;
            }

            Enqueue(databaseKey);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private void OnCommitted(CommittedOpBatch batch)
    {
        if (Unblock(batch))
        {
            Enqueue(batch.DatabaseKey);
            return;
        }

        for (var i = 0; i < batch.Entries.Count; i++)
        {
            if (batch.Entries[i].Kind is OpLogKinds.CollectionCreate or OpLogKinds.CollectionAddField or OpLogKinds.IndexCreate or OpLogKinds.IndexDrop)
            {
                Enqueue(batch.DatabaseKey);
                return;
            }
        }
    }

    private bool Unblock(CommittedOpBatch batch)
    {
        lock (_stateLock)
        {
            if (!_blocked.TryGetValue(batch.DatabaseKey, out var entries))
            {
                return false;
            }

            var released = false;
            List<DeclaredIndexKey>? cleared = null;
            foreach (var entry in batch.Entries)
            {
                if (entry.Kind == OpLogKinds.DocumentInsert)
                {
                    continue;
                }

                foreach (var (key, watched) in entries)
                {
                    if (watched.Contains(entry.Collection))
                    {
                        (cleared ??= []).Add(key);
                    }
                }

                if (cleared is { Count: > 0 })
                {
                    foreach (var key in cleared)
                    {
                        entries.Remove(key);
                    }

                    cleared.Clear();
                    released = true;
                }
            }

            if (entries.Count == 0)
            {
                _blocked.Remove(batch.DatabaseKey);
            }

            return released;
        }
    }

    private void ForgetDatabase(string databaseKey)
    {
        var prefix = databaseKey + '\n';
        lock (_stateLock)
        {
            _blocked.Remove(databaseKey);
            _failedAttempts.Remove(databaseKey);
            _deferralLogged.Remove(databaseKey);
            _unrepairableLogged.RemoveWhere(entry => entry.StartsWith(prefix, StringComparison.Ordinal));
        }
    }

    private void Enqueue(string databaseKey)
    {
        lock (_stateLock)
        {
            if (!_pending.Add(databaseKey))
            {
                return;
            }
        }

        _databasesToIndex.Writer.TryWrite(databaseKey);
    }

    private void DisposeSubscriptions()
    {
        var subscriptions = Interlocked.Exchange(ref _subscriptions, []);
        foreach (var subscription in subscriptions)
        {
            subscription.Dispose();
        }
    }

    [LoggerMessage(EventId = 8200, Level = LogLevel.Information, Message = "Built default index {IndexName} on database {DatabaseKey} over {Rows} rows; write gate held {HeldMs} ms")]
    private static partial void LogBuilt(ILogger logger, string indexName, string databaseKey, long rows, long heldMs);

    [LoggerMessage(EventId = 8201, Level = LogLevel.Information, Message = "Dropped default index {IndexName} on database {DatabaseKey}; write gate held {HeldMs} ms")]
    private static partial void LogDropped(ILogger logger, string indexName, string databaseKey, long heldMs);

    [LoggerMessage(EventId = 8202, Level = LogLevel.Warning, Message = "Default indexes {Indexes} on database {DatabaseKey} are not built because their collections exceed " + MaxRowsVariable + "={MaxRows} rows. Building one holds this database's write gate for its whole build, expected {ExpectedHold}. To build them, set " + MaxRowsVariable + " to at least {NeededRows} and restart the node in a maintenance window; the variable applies to every database on the node. Logged once per database until the node restarts.")]
    private static partial void LogDeferred(ILogger logger, string databaseKey, string indexes, long maxRows, string expectedHold, long neededRows);

    [LoggerMessage(EventId = 8203, Level = LogLevel.Warning, Message = "Default index step failed on database {DatabaseKey} (attempt {Attempt} of {Attempts}); retrying in {RetryMinutes} min: {Detail}")]
    private static partial void LogStepFailed(ILogger logger, string databaseKey, int attempt, int attempts, long retryMinutes, string detail);

    [LoggerMessage(EventId = 8204, Level = LogLevel.Error, Message = "Default index step failed on database {DatabaseKey} after {Attempts} retries; it resumes when the database is next opened or its schema changes: {Detail}")]
    private static partial void LogRetriesExhausted(ILogger logger, string databaseKey, int attempts, string detail);

    [LoggerMessage(EventId = 8205, Level = LogLevel.Error, Message = "Default index step crashed on database {DatabaseKey}")]
    private static partial void LogStepCrashed(ILogger logger, string databaseKey, Exception exception);

    [LoggerMessage(EventId = 8206, Level = LogLevel.Warning, Message = "Repaired declared index {IndexName} on collection {Collection} of database {DatabaseKey}: it read a promoted field from _extra, so it was rebuilt over {Rows} rows; write gate held {HeldMs} ms; {Evicted} rows evicted as unique-conflict losers by the replication winner rule (ids logged before this line in event 8207), {Reinstated} displaced rows reinstated, {RowsAfter} rows now. Durable record: their doc versions are tombstoned at their own hlc and their ops stay in the op log.")]
    private static partial void LogDeclaredRepaired(ILogger logger, string indexName, string collection, string databaseKey, long rows, long heldMs, int evicted, int reinstated, long rowsAfter);

    [LoggerMessage(EventId = 8207, Level = LogLevel.Warning, Message = "Declared index {IndexName} on collection {Collection} of database {DatabaseKey} evicted ids, part {Part} of {Parts}: {Ids}")]
    private static partial void LogDeclaredEvicted(ILogger logger, string indexName, string collection, string databaseKey, int part, int parts, string ids);

    [LoggerMessage(EventId = 8208, Level = LogLevel.Warning, Message = "Declared index {IndexName} on collection {Collection} of database {DatabaseKey} cannot be checked or repaired: {Reason}. Logged once per index until the node restarts.")]
    private static partial void LogDeclaredUnrepairable(ILogger logger, string indexName, string collection, string databaseKey, string reason);

    [LoggerMessage(EventId = 8209, Level = LogLevel.Warning, Message = "Declared index {IndexName} on collection {Collection} of database {DatabaseKey} was not repaired; the attempt was rolled back and the index is skipped until a change to {RetryOn} or a restart: {Reason}")]
    private static partial void LogDeclaredBlocked(ILogger logger, string indexName, string collection, string databaseKey, string retryOn, string reason);
}
