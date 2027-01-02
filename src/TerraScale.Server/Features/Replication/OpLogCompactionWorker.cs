using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public sealed partial class OpLogCompactionWorker(
    DocumentEngine engine,
    ReplicationCoordinator coordinator,
    ReplicationConfig replicationConfig,
    PeerDiscovery discovery,
    SystemStore systemStore,
    OpLogCompactionConfig config,
    OpLogCompactionReport report,
    CascadeSplitReport splits,
    TimeProvider timeProvider,
    ILogger<OpLogCompactionWorker> logger) : BackgroundService
{
    private readonly bool _isConfiguredStandalone = config.Enabled
        && replicationConfig.PeersFilePath is null
        && replicationConfig.PeersEnvRaw is null
        && !discovery.IsConfigured;
    private static readonly TimeSpan WarnInterval = TimeSpan.FromHours(1);

    private static readonly TimeSpan InfoInterval = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan MinSleep = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan PeerHeldRecheck = TimeSpan.FromMinutes(15);

    private static readonly TimeSpan SilentPeerLimit = TimeSpan.FromSeconds(60);

    private readonly Lock _lock = new();
    private readonly Dictionary<string, DateTimeOffset> _due = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ScanState> _scans = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _holdAdvances = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _warnedAt = new(StringComparer.Ordinal);
    private IDisposable[] _subscriptions = [];
    private readonly HashSet<string> _tallied = new(StringComparer.Ordinal);
    private Tally _tally;
    private DateTimeOffset _lastInfoAt;

    private readonly record struct ScanState(long RestoreEpoch, long ScannedThrough, DateTimeOffset LastFullScan, long Horizon, DateTimeOffset HeldSince, bool PeerHeld = false);

    private record struct Tally(long Removed, int Passes, OpLogCompactionPass? Largest, TimeSpan LongestGateHold);

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        if (!config.Enabled)
        {
            engine.StandaloneCheck = static () => false;
            LogDisabled(logger, OpLogCompactionConfig.EnabledVariable);
            return Task.CompletedTask;
        }

        engine.StandaloneCheck = () => _isConfiguredStandalone;

        _lastInfoAt = timeProvider.GetUtcNow();
        if (coordinator.OpLogHolds.LoadDetail is { } detail)
        {
            LogHoldsReset(logger, OpLogHolds.FileName, detail);
        }

        _subscriptions =
        [
            engine.AddLocalCommitListener(OnCommitted),
            engine.AddRemoteApplyListener(OnCommitted),
            engine.AddRemoteSupersededListener(OnGrown),
            engine.AddDatabaseDeletedListener(deleted => Forget(deleted.DatabaseKey)),
            engine.AddDatabaseRestoredListener(restored => Restart(restored.DatabaseKey)),
        ];
        coordinator.OpLogHolds.Advanced += OnHoldAdvanced;
        var now = timeProvider.GetUtcNow();
        lock (_lock)
        {
            foreach (var store in PlatformReplication.Stores)
            {
                _due[store] = now;
            }

            foreach (var (databaseKey, _, _) in engine.ListHotDatabases())
            {
                _due.TryAdd(databaseKey, now);
            }
        }

        LogStarted(logger, (long)config.Retention.TotalSeconds, (long)config.PeerHoldBound.TotalSeconds, (long)config.Interval.TotalSeconds, config.BatchSize);
        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        DisposeSubscriptions();
        await base.StopAsync(cancellationToken);
        if (!config.Enabled)
        {
            return;
        }

        try
        {
            await FlushHoldsAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            LogHoldsFlushFailed(logger, OpLogHolds.FileName, "The server ran out of time to stop.");
        }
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
            while (!stoppingToken.IsCancellationRequested)
            {
                var sleep = config.Interval;
                try
                {
                    sleep = await SweepAsync(stoppingToken);
                    await FlushHoldsAsync(stoppingToken);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException && !(exception is OperationCanceledException && stoppingToken.IsCancellationRequested))
                {
                    LogSweepCrashed(logger, exception);
                }

                await Task.Delay(sleep, timeProvider, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async ValueTask<TimeSpan> SweepAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var ready = TakeDue(now);
        for (var i = 0; i < ready.Count && !cancellationToken.IsCancellationRequested; i++)
        {
            try
            {
                await CompactAsync(ready[i], cancellationToken);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException && !(exception is OperationCanceledException && cancellationToken.IsCancellationRequested))
            {
                Schedule(ready[i], timeProvider.GetUtcNow() + config.Interval);
                LogPassCrashed(logger, ready[i], exception);
            }
        }

        LogTally(timeProvider.GetUtcNow());
        return NextSleep(timeProvider.GetUtcNow());
    }

    private List<string> TakeDue(DateTimeOffset now)
    {
        var ready = new List<(string DatabaseKey, DateTimeOffset Due)>();
        int pending;
        lock (_lock)
        {
            foreach (var (databaseKey, due) in _due)
            {
                if (due <= now)
                {
                    ready.Add((databaseKey, due));
                }
            }

            foreach (var (databaseKey, _) in ready)
            {
                _due.Remove(databaseKey);
            }

            pending = _due.Count;
        }

        report.NotePending(pending);
        ready.Sort(static (a, b) =>
        {
            var system = PlatformReplication.IsStore(b.DatabaseKey).CompareTo(PlatformReplication.IsStore(a.DatabaseKey));
            return system != 0 ? system : a.Due.CompareTo(b.Due);
        });
        return ready.ConvertAll(static r => r.DatabaseKey);
    }

    private TimeSpan NextSleep(DateTimeOffset now)
    {
        var sleep = config.Interval;
        lock (_lock)
        {
            foreach (var due in _due.Values)
            {
                var wait = due - now;
                if (wait < sleep)
                {
                    sleep = wait;
                }
            }
        }

        return sleep < MinSleep ? MinSleep : sleep;
    }

    private async ValueTask CompactAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var scan = ReadScan(databaseKey, now);
        var peers = discovery.GetPeers();
        var replicaPeers = await ResolveReplicaPeersAsync(databaseKey, peers, cancellationToken);
        var names = replicaPeers ?? PeerNames(peers);
        var advances = HoldAdvancesOf(databaseKey);
        var resolution = coordinator.OpLogHolds.Resolve(databaseKey, names, scan.RestoreEpoch, config.PeerHoldBound);
        var scanned = now - scan.LastFullScan >= config.FullRescanEvery ? 0 : scan.ScannedThrough;
        var standalone = _isConfiguredStandalone && peers.Count == 0;
        var maxBatches = standalone ? Math.Max(config.MaxBatches, 200) : config.MaxBatches;
        var plan = new OpLogCompactionPlan(scan.RestoreEpoch, resolution.Holds, now - config.Retention, now - config.DeletedRetention, scanned, config.BatchSize, maxBatches, config.BatchPause)
        {
            SettledHorizon = _isConfiguredStandalone ? ResolveSettledHorizon(replicaPeers, peers.Count, resolution) : 0,
            CompactLiveWrites = standalone,
            Standalone = standalone,
        };
        var outcome = await engine.CompactOpLogAsync(databaseKey, plan, cancellationToken);
        await PruneStalePeerCursorsAsync(databaseKey, peers, now, cancellationToken);
        await CountSplitsOnceAsync(databaseKey, cancellationToken);
        _ = outcome switch
        {
            OpLogCompactionPass pass => HandleCompacted(databaseKey, pass, resolution.Stale, scan, scanned == 0 ? now : scan.LastFullScan, now, advances),
            OpLogCompactionCold => HandleCold(databaseKey),
            OpLogEpochMoved moved => HandleEpochMoved(databaseKey, moved.RestoreEpoch, now),
            StorageFailure failure => HandlePassFailed(databaseKey, failure.Detail, now),
        };
    }

    private async ValueTask<string[]?> ResolveReplicaPeersAsync(string databaseKey, IReadOnlyList<PeerDescriptor> peers, CancellationToken cancellationToken)
    {
        if (PlatformReplication.IsStore(databaseKey))
        {
            return PlatformReplication.IsReplicatedStore(databaseKey) ? PeerNames(peers) : null;
        }

        if (!TieredStorageService.TryParseDatabaseKey(databaseKey, out var projectId, out var databaseName))
        {
            return null;
        }

        var lookup = await systemStore.GetDatabaseByNameAsync(projectId, databaseName, cancellationToken);
        return lookup switch
        {
            DatabaseInfo info => FilterPeerNamesByRegions(peers, info.Regions),
            SystemNotFound => null,
            SystemStorageError => null,
        };
    }

    private static string[] PeerNames(IReadOnlyList<PeerDescriptor> peers)
    {
        var names = new string[peers.Count];
        for (var i = 0; i < peers.Count; i++)
        {
            names[i] = peers[i].Node;
        }

        return names;
    }

    private static string[] FilterPeerNamesByRegions(IReadOnlyList<PeerDescriptor> peers, IReadOnlyList<string>? regions)
    {
        if (regions is null || regions.Count == 0 || peers.Count == 0)
        {
            return PeerNames(peers);
        }

        var matched = new List<string>(peers.Count);
        for (var i = 0; i < peers.Count; i++)
        {
            if (DatabaseRegions.AllowsRegion(regions, peers[i].Region))
            {
                matched.Add(peers[i].Node);
            }
        }

        return matched.Count == 0 ? [] : [.. matched];
    }

    private long ResolveSettledHorizon(string[]? replicaPeers, int configuredPeerCount, OpLogHoldResolution resolution)
    {
        if (replicaPeers is null || resolution.Stale.Count > 0 || (discovery.IsConfigured && configuredPeerCount == 0))
        {
            return 0;
        }

        if (replicaPeers.Length == 0)
        {
            return long.MaxValue;
        }

        var holds = new Dictionary<string, long>(resolution.Holds.Count, StringComparer.Ordinal);
        for (var i = 0; i < resolution.Holds.Count; i++)
        {
            holds[resolution.Holds[i].PeerNode] = resolution.Holds[i].Seq;
        }

        var settled = long.MaxValue;
        for (var i = 0; i < replicaPeers.Length; i++)
        {
            var peer = replicaPeers[i];
            if (discovery.IsSilentFor(peer, SilentPeerLimit) || !holds.TryGetValue(peer, out var seq) || seq <= 0)
            {
                return 0;
            }

            if (seq < settled)
            {
                settled = seq;
            }
        }

        return settled;
    }

    private async ValueTask PruneStalePeerCursorsAsync(string databaseKey, IReadOnlyList<PeerDescriptor> peers, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (discovery.IsConfigured && peers.Count == 0)
        {
            return;
        }

        var activePeers = new HashSet<string>(peers.Count + 1, StringComparer.Ordinal) { replicationConfig.NodeId };
        for (var i = 0; i < peers.Count; i++)
        {
            activePeers.Add(peers[i].Node);
        }

        var retention = config.PeerHoldBound > DocumentEngine.SettledOpRetention
            ? config.PeerHoldBound
            : DocumentEngine.SettledOpRetention;
        var outcome = await engine.PruneStalePeerCursorsAsync(databaseKey, activePeers, now - retention, cancellationToken);
        if (outcome is StorageFailure failure && ShouldWarn($"cursors:{databaseKey}", now))
        {
            LogPassFailed(logger, databaseKey, failure.Detail);
        }
    }

    private int HandleCompacted(string databaseKey, OpLogCompactionPass pass, IReadOnlyList<OpLogHoldView> stale, ScanState scan, DateTimeOffset lastFullScan, DateTimeOffset now, long advances)
    {
        WarnStalePeers(databaseKey, pass, stale, now);
        Completed(pass, scan, lastFullScan, now, HoldAdvancesOf(databaseKey) != advances);
        return 0;
    }

    private int HandleCold(string databaseKey)
    {
        Forget(databaseKey);
        return 0;
    }

    private int HandleEpochMoved(string databaseKey, long restoreEpoch, DateTimeOffset now)
    {
        lock (_lock)
        {
            _scans[databaseKey] = new ScanState(restoreEpoch, 0, DateTimeOffset.MinValue, 0, now);
        }

        Schedule(databaseKey, now);
        return 0;
    }

    private int HandlePassFailed(string databaseKey, string detail, DateTimeOffset now)
    {
        Schedule(databaseKey, now + config.Interval);
        if (ShouldWarn($"fail:{databaseKey}", now))
        {
            LogPassFailed(logger, databaseKey, detail);
        }

        return 0;
    }

    private ScanState ReadScan(string databaseKey, DateTimeOffset now)
    {
        lock (_lock)
        {
            if (_scans.TryGetValue(databaseKey, out var scan))
            {
                return scan;
            }
        }

        return new ScanState(engine.GetCachedRestoreEpoch(databaseKey), 0, DateTimeOffset.MinValue, 0, now);
    }

    private void Completed(OpLogCompactionPass pass, ScanState previous, DateTimeOffset lastFullScan, DateTimeOffset now, bool holdAdvancedDuringPass)
    {
        var held = pass.HeldBy is OpLogHeldByPeer or OpLogHeldByConsumer;
        var heldSince = held && previous.Horizon == pass.Horizon ? previous.HeldSince : now;
        lock (_lock)
        {
            _scans[pass.DatabaseKey] = new ScanState(pass.RestoreEpoch, pass.ScannedThrough, lastFullScan, pass.Horizon, heldSince, pass.HeldBy is OpLogHeldByPeer);
        }

        var prior = report.Get(pass.DatabaseKey);
        report.Record(new OpLogDatabaseStatus(
            pass.DatabaseKey,
            pass.Rows,
            pass.LastSeq,
            pass.Horizon,
            Describe(pass.HeldBy),
            HeldAt(pass.HeldBy),
            held ? heldSince : null,
            now,
            pass.Removed > 0 ? now : prior?.LastCompactedAt,
            pass.Removed,
            (prior?.RemovedTotal ?? 0) + pass.Removed));
        if (held && pass.Horizon < pass.LastSeq - 1 && now - heldSince > config.PeerHoldBound && ShouldWarn($"held:{pass.DatabaseKey}", now))
        {
            var heldBy = Describe(pass.HeldBy);
            LogHorizonHeld(logger, pass.DatabaseKey, pass.Horizon, heldBy, (long)(now - heldSince).TotalHours, pass.LastSeq - pass.Horizon, pass.Rows);
        }

        if (pass.Removed > 0)
        {
            Accumulate(pass);
        }

        Schedule(pass.DatabaseKey, NextDue(pass, now, holdAdvancedDuringPass));
    }

    private DateTimeOffset? NextDue(OpLogCompactionPass pass, DateTimeOffset now, bool holdAdvancedDuringPass)
    {
        if (pass.MoreWork)
        {
            return now;
        }

        if (pass.TailWaits && pass.HeldBy is OpLogNotHeld)
        {
            return now + config.Interval;
        }

        return pass.HeldBy switch
        {
            OpLogHeldByPeer => now + (PeerHeldRecheck > config.Interval && !holdAdvancedDuringPass ? PeerHeldRecheck : config.Interval),
            OpLogHeldByConsumer => now + config.Interval,
            OpLogHeldByRetention => Later(pass.OldestRetainedAt is { } oldest ? oldest + config.Retention : now, now + config.Interval),
            OpLogNotHeld => Earlier(
                pass.LastWriteAt + config.DeletedRetention + config.Interval is { } settled && settled > now ? settled : null,
                pass.DeleteEffectsExpireAt is { } expires ? Later(expires + config.Interval, now + config.Interval) : null),
        };
    }

    private static DateTimeOffset? Earlier(DateTimeOffset? a, DateTimeOffset? b) => a is { } x && b is { } y ? (x < y ? x : y) : a ?? b;

    private static DateTimeOffset Later(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    private void WarnStalePeers(string databaseKey, OpLogCompactionPass pass, IReadOnlyList<OpLogHoldView> stale, DateTimeOffset now)
    {
        for (var i = 0; i < stale.Count; i++)
        {
            var peer = stale[i];
            var behind = Math.Max(0, pass.LastSeq - peer.Seq);
            if (behind > 0 && ShouldWarn($"peer:{databaseKey}:{peer.PeerNode}", now))
            {
                LogPeerReleased(logger, databaseKey, peer.PeerNode, peer.Seq, behind, peer.ReportedAt, (long)config.PeerHoldBound.TotalHours);
            }
        }
    }

    private bool ShouldWarn(string key, DateTimeOffset now)
    {
        lock (_lock)
        {
            if (_warnedAt.TryGetValue(key, out var last) && now - last < WarnInterval)
            {
                return false;
            }

            _warnedAt[key] = now;
            return true;
        }
    }

    private void Accumulate(OpLogCompactionPass pass)
    {
        lock (_lock)
        {
            _tally.Removed += pass.Removed;
            _tally.Passes++;
            _tallied.Add(pass.DatabaseKey);
            if (_tally.Largest is not { } largest || pass.Removed > largest.Removed)
            {
                _tally.Largest = pass;
            }

            if (pass.LongestGateHold > _tally.LongestGateHold)
            {
                _tally.LongestGateHold = pass.LongestGateHold;
            }
        }
    }

    private void LogTally(DateTimeOffset now)
    {
        Tally tally;
        int databases;
        lock (_lock)
        {
            if (_tally.Removed == 0 || now - _lastInfoAt < InfoInterval)
            {
                return;
            }

            tally = _tally;
            databases = _tallied.Count;
            _tally = default;
            _tallied.Clear();
            _lastInfoAt = now;
        }

        if (tally.Largest is { } largest)
        {
            var heldBy = Describe(largest.HeldBy);
            LogCompacted(logger, tally.Removed, databases, tally.Passes, largest.DatabaseKey, largest.Removed, largest.Rows, largest.Horizon, heldBy, (long)tally.LongestGateHold.TotalMilliseconds);
        }
    }

    private void OnCommitted(CommittedOpBatch batch) => OnGrown(batch.DatabaseKey);

    private void OnGrown(string databaseKey)
    {
        var delay = _isConfiguredStandalone && discovery.GetPeers().Count == 0 && config.Interval > TimeSpan.FromSeconds(2) ? TimeSpan.FromSeconds(2) : config.Interval;
        var due = timeProvider.GetUtcNow() + delay;
        lock (_lock)
        {
            _due.TryAdd(databaseKey, due);
        }
    }

    private void OnHoldAdvanced(string databaseKey)
    {
        var due = timeProvider.GetUtcNow() + config.Interval;
        lock (_lock)
        {
            _holdAdvances[databaseKey] = (_holdAdvances.TryGetValue(databaseKey, out var count) ? count : 0) + 1;
            if (_scans.TryGetValue(databaseKey, out var scan) && scan.PeerHeld)
            {
                _due[databaseKey] = _due.TryGetValue(databaseKey, out var existing) && existing < due ? existing : due;
            }
        }
    }

    private long HoldAdvancesOf(string databaseKey)
    {
        lock (_lock)
        {
            return _holdAdvances.TryGetValue(databaseKey, out var count) ? count : 0;
        }
    }

    private void Schedule(string databaseKey, DateTimeOffset? due)
    {
        if (due is not { } at)
        {
            return;
        }

        lock (_lock)
        {
            _due[databaseKey] = _due.TryGetValue(databaseKey, out var existing) && existing < at ? existing : at;
        }
    }

    private void Forget(string databaseKey)
    {
        lock (_lock)
        {
            _due.Remove(databaseKey);
            _scans.Remove(databaseKey);
            _holdAdvances.Remove(databaseKey);
            _splitsCounted.Remove(databaseKey);
        }

        report.Forget(databaseKey);
        splits.Forget(databaseKey);
    }

    private void Restart(string databaseKey)
    {
        lock (_lock)
        {
            _scans.Remove(databaseKey);
            _splitsCounted.Remove(databaseKey);
            _due[databaseKey] = timeProvider.GetUtcNow() + config.Interval;
        }
    }

    private async ValueTask FlushHoldsAsync(CancellationToken cancellationToken)
    {
        var flushed = await coordinator.OpLogHolds.FlushAsync(cancellationToken);
        var flushFailure = flushed switch
        {
            OpLogHoldsFlushed => string.Empty,
            OpLogHoldsFlushFailed failed => failed.Detail,
        };
        if (flushFailure.Length > 0 && ShouldWarn("flush", timeProvider.GetUtcNow()))
        {
            LogHoldsFlushFailed(logger, OpLogHolds.FileName, flushFailure);
        }
    }

    private static string Describe(OpLogHolder holder) => holder switch
    {
        OpLogHeldByPeer peer => $"peer {peer.PeerNode}",
        OpLogHeldByConsumer consumer => $"consumer {consumer.Consumer.Consumer}",
        OpLogHeldByRetention => "retention",
        OpLogNotHeld => "none",
    };

    private static long HeldAt(OpLogHolder holder) => holder switch
    {
        OpLogHeldByPeer peer => peer.Seq,
        OpLogHeldByConsumer consumer => consumer.Consumer.Seq,
        OpLogHeldByRetention => 0,
        OpLogNotHeld => 0,
    };

    private void DisposeSubscriptions()
    {
        coordinator.OpLogHolds.Advanced -= OnHoldAdvanced;
        var subscriptions = Interlocked.Exchange(ref _subscriptions, []);
        foreach (var subscription in subscriptions)
        {
            subscription.Dispose();
        }
    }

    [LoggerMessage(EventId = 7170, Level = LogLevel.Information, Message = "Op-log compaction removed {Removed} ops from {Databases} databases in {Passes} passes; most from {DatabaseKey} ({DatabaseRemoved} removed, {Rows} rows left, horizon seq {Horizon} held by {HeldBy}); longest write-gate hold {GateHoldMs} ms")]
    private static partial void LogCompacted(ILogger logger, long removed, int databases, int passes, string databaseKey, long databaseRemoved, long rows, long horizon, string heldBy, long gateHoldMs);

    [LoggerMessage(EventId = 7171, Level = LogLevel.Information, Message = "Op-log compaction started: retention {RetentionSeconds} s, peer hold bound {BoundSeconds} s, interval {IntervalSeconds} s, batch {BatchSize} ops")]
    private static partial void LogStarted(ILogger logger, long retentionSeconds, long boundSeconds, long intervalSeconds, int batchSize);

    [LoggerMessage(EventId = 7172, Level = LogLevel.Warning, Message = "Op-log compaction of database {DatabaseKey} no longer waits for peer {PeerNode}: it holds this node's log through seq {HeldSeq}, {Behind} ops behind, and has not reported since {ReportedAt} (bound {BoundHours} h). Superseded ops above its hold are now compacted; when it returns it catches up from the remaining log or by a full copy. Logged once per hour while it lasts.")]
    private static partial void LogPeerReleased(ILogger logger, string databaseKey, string peerNode, long heldSeq, long behind, DateTimeOffset reportedAt, long boundHours);

    [LoggerMessage(EventId = 7173, Level = LogLevel.Warning, Message = "Op-log horizon of database {DatabaseKey} has been held at seq {Horizon} by {HeldBy} for {Hours} h; {Behind} ops above it and {Rows} rows are retained. Logged once per hour while it lasts.")]
    private static partial void LogHorizonHeld(ILogger logger, string databaseKey, long horizon, string heldBy, long hours, long behind, long rows);

    [LoggerMessage(EventId = 7174, Level = LogLevel.Warning, Message = "Op-log compaction pass on database {DatabaseKey} failed; retrying next interval: {Detail}")]
    private static partial void LogPassFailed(ILogger logger, string databaseKey, string detail);

    [LoggerMessage(EventId = 7175, Level = LogLevel.Error, Message = "Op-log compaction pass on database {DatabaseKey} crashed; retrying next interval")]
    private static partial void LogPassCrashed(ILogger logger, string databaseKey, Exception exception);

    [LoggerMessage(EventId = 7176, Level = LogLevel.Error, Message = "Op-log compaction sweep crashed; retrying next interval")]
    private static partial void LogSweepCrashed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 7177, Level = LogLevel.Warning, Message = "Op-log peer holds could not be saved to {FileName}; they stay in memory and are retried: {Detail}")]
    private static partial void LogHoldsFlushFailed(ILogger logger, string fileName, string detail);

    [LoggerMessage(EventId = 7178, Level = LogLevel.Warning, Message = "Op-log peer holds file {FileName} was unreadable and was reset; every peer holds nothing until it next reports, so compaction waits: {Detail}")]
    private static partial void LogHoldsReset(ILogger logger, string fileName, string detail);

    [LoggerMessage(EventId = 7179, Level = LogLevel.Information, Message = "Op-log compaction is off ({Variable}=off)")]
    private static partial void LogDisabled(ILogger logger, string variable);
}
