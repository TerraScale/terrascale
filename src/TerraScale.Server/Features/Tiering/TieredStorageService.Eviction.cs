using System.Collections.Concurrent;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Backups;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;
using TerraScale.Storage;

namespace TerraScale.Server.Features.Tiering;

public sealed record TierEvictionPassResult(
    int Scanned,
    int Evicted,
    int Failed,
    long HotBytesBefore,
    long HotBytesAfter,
    IReadOnlyList<string> EvictedKeys)
{
    public int Deferred { get; init; }

    public bool HasMore { get; init; }
}

public sealed partial class TieredStorageService
{
    private const string ProjectKeyPrefix = "p_";

    public static readonly TimeSpan MinimumHotResidency = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan OutboxHoldWaitBudget = TimeSpan.FromMilliseconds(200);

    private static readonly TimeSpan OutboxHoldPollInterval = TimeSpan.FromMilliseconds(5);

    private const int MaxCooldownEntries = 4_096;

    private static readonly TimeSpan ConflictBaseCooldown = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan ConflictMaxCooldown = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan FailureBaseCooldown = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan FailureMaxCooldown = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, EvictionCooldown> _evictionCooldowns = new(StringComparer.Ordinal);

    private readonly record struct EvictionCooldown(DateTimeOffset RetryAfter, int Failures);

    private const string PeersBehindMessage = "Peers have not caught up with this database yet; eviction deferred.";

    private const string ConsistencyMessage = "This server keeps a local copy for strong or regional consistency.";

    public const string PinnedMessage = "Live queries are open on this database; retry the eviction once they close.";

    public const string OutboxHeldMessage = "Webhook deliveries are still being recorded for this database; retry the eviction once they are recorded.";

    public const string ParkedBacklogMessage = "Database has parked replication ops waiting to drain; retry the eviction once they settle.";

    public static bool TryParseDatabaseKey(string databaseKey, out string projectId, out string databaseName)
    {
        projectId = string.Empty;
        databaseName = string.Empty;
        if (!databaseKey.StartsWith(ProjectKeyPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var rest = databaseKey.AsSpan(ProjectKeyPrefix.Length);
        var separator = rest.IndexOf('_');
        if (separator <= 0 || separator == rest.Length - 1)
        {
            return false;
        }

        var parsedProject = new string(rest[..separator]);
        var parsedName = new string(rest[(separator + 1)..]);
        if (!Identifiers.IsValidDocumentId(parsedProject) || !Identifiers.IsValidName(parsedName))
        {
            return false;
        }

        projectId = parsedProject;
        databaseName = parsedName;
        return true;
    }

    public long LocalBytes(string databaseKey)
    {
        var path = LocalDatabasePath(databaseKey);
        return FileLength(path) + FileLength($"{path}-wal");
    }

    public const string SystemDatabaseProtectedMessage = "The internal system database cannot be evicted to cold storage.";

    public ValueTask<TierEvictOutcome> EvictDatabaseNowAsync(string projectId, string databaseName, CancellationToken cancellationToken) =>
        PlatformIdentity.IsProtectedDatabase(projectId, databaseName)
            ? ValueTask.FromResult<TierEvictOutcome>(new TierEvictConflict(SystemStore.SystemDb, SystemDatabaseProtectedMessage))
            : EvictKeyAsync(SystemStore.ProjectDbKey(projectId, databaseName), projectId, databaseName, automatic: false, cancellationToken);

    public async ValueTask<StorageStatusOutcome> GetStatusAsync(string projectId, string databaseName, CancellationToken cancellationToken)
    {
        var databaseKey = SystemStore.ResolveEngineKey(projectId, databaseName);
        var state = await _store.GetAsync(databaseKey, cancellationToken);
        var stateFailure = state switch
        {
            DatabaseStorageState => (TierStorageFailure?)null,
            TierStateMissing => null,
            TierStorageFailure failure => failure,
        };
        if (stateFailure is { } failedState)
        {
            return failedState;
        }

        var epoch = await ReadRestoreEpochAsync(databaseKey, cancellationToken);
        var epochFailure = epoch switch
        {
            long => (TierStorageFailure?)null,
            TierStorageFailure failure => failure,
        };
        if (epochFailure is { } failedEpoch)
        {
            return failedEpoch;
        }

        var restoreEpoch = epoch switch
        {
            long value => value,
            TierStorageFailure => 0L,
        };
        var known = state switch
        {
            DatabaseStorageState found => found,
            TierStateMissing => null,
            TierStorageFailure => null,
        };
        if (!File.Exists(LocalDatabasePath(databaseKey)))
        {
            var tier = known is { Tier: StorageTier.Cold } ? StorageTier.Cold : StorageTier.Hot;
            return BuildStatus(databaseKey, projectId, databaseName, tier, 0, known?.LastSeq ?? 0, known?.MaxHlc ?? 0, known, restoreEpoch);
        }

        var summary = await _engine.GetReplicationSummaryAsync(databaseKey, cancellationToken);
        return summary switch
        {
            DatabaseReplicationSummary s => BuildStatus(
                databaseKey, projectId, databaseName, StorageTier.Hot, LocalBytes(databaseKey), s.LastSeq, s.MaxHlc, known, restoreEpoch),
            StorageFailure f => new TierStorageFailure(f.Detail),
        };
    }

    public async ValueTask<TierEvictionPassResult> RunEvictionPassAsync(CancellationToken cancellationToken)
    {
        if (!IsEnabled)
        {
            return new TierEvictionPassResult(0, 0, 0, 0, 0, []);
        }

        var now = _timeProvider.GetUtcNow();
        var candidates = CollectCandidates();
        var hotBefore = candidates.Sum(static c => c.Bytes);
        var hotBytes = hotBefore;
        var targetBytes = _config.HotMaxBytes - _config.HotMaxBytes / 100 * (100 - _config.HotTargetPercent);
        var earlyIdle = TimeSpan.FromTicks(Math.Max(MinimumHotResidency.Ticks, _config.IdleAfter.Ticks / 2));
        var minimumIdle = hotBefore > _config.HotMaxBytes ? MinimumHotResidency : earlyIdle;
        var evicted = new List<string>();
        var failed = 0;
        var deferred = 0;
        var scanned = candidates.Count;
        candidates.RemoveAll(candidate => candidate.IdleFor < _config.IdleAfter
            && (hotBefore <= targetBytes || candidate.IdleFor < minimumIdle));
        if (candidates.Count == 0)
        {
            return new TierEvictionPassResult(scanned, 0, 0, hotBefore, hotBefore, []);
        }

        if (hotBefore > targetBytes)
        {
            candidates.Sort(static (a, b) => EvictionPriority(b).CompareTo(EvictionPriority(a)));
        }
        else
        {
            candidates.Sort(static (a, b) => b.IdleFor.CompareTo(a.IdleFor));
        }

        var idleBatch = new List<EvictionCandidate>();
        var budgetOnly = new List<EvictionCandidate>();
        for (var i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            if (_livePins.IsPinned(candidate.DatabaseKey) || IsInCooldown(candidate.DatabaseKey, now))
            {
                deferred++;
                continue;
            }

            if (candidate.IdleFor >= _config.IdleAfter)
            {
                idleBatch.Add(candidate);
            }
            else if (candidate.IdleFor >= MinimumHotResidency)
            {
                budgetOnly.Add(candidate);
            }
        }

        var budget = _config.MaxEvictionsPerPass;
        var hasMore = false;
        var uploadsRefused = false;
        if (idleBatch.Count > 0)
        {
            var take = Math.Min(idleBatch.Count, budget);
            hasMore |= idleBatch.Count > take;
            var idleResults = await ExecuteIdleBatchAsync(idleBatch, take, cancellationToken);
            for (var i = 0; i < idleResults.Count; i++)
            {
                uploadsRefused |= idleResults[i].Outcome is TierUploadRefused;
                RecordPassOutcome(idleResults[i].Candidate, idleResults[i].Outcome, idle: true, evicted, ref hotBytes, ref failed, ref deferred);
            }

            budget -= take;
        }

        for (var i = 0; i < budgetOnly.Count; i++)
        {
            if (uploadsRefused || hotBytes <= targetBytes)
            {
                break;
            }

            if (hotBytes <= _config.HotMaxBytes && budgetOnly[i].IdleFor < earlyIdle && _config.HotTargetPercent < 100) { continue; }
            if (budget <= 0)
            {
                hasMore = true;
                break;
            }

            var candidate = budgetOnly[i];
            var outcome = await EvictKeyAsync(candidate.DatabaseKey, candidate.ProjectId, candidate.DatabaseName, automatic: true, cancellationToken);
            uploadsRefused = outcome is TierUploadRefused;
            RecordPassOutcome(candidate, outcome, idle: false, evicted, ref hotBytes, ref failed, ref deferred);
            budget--;
        }

        return new TierEvictionPassResult(scanned, evicted.Count, failed, hotBefore, hotBytes, evicted)
        {
            Deferred = deferred,
            HasMore = hasMore && !uploadsRefused,
        };
    }

    private readonly record struct CandidateEvictResult(EvictionCandidate Candidate, TierEvictOutcome Outcome);

    private async ValueTask<IReadOnlyList<CandidateEvictResult>> ExecuteIdleBatchAsync(
        List<EvictionCandidate> idleBatch,
        int take,
        CancellationToken cancellationToken)
    {
        var results = new ConcurrentQueue<CandidateEvictResult>();
        var refused = 0;
        var concurrency = Math.Min(_config.EvictionConcurrency, take);
        if (concurrency <= 1)
        {
            for (var i = 0; i < take && refused == 0; i++)
            {
                var candidate = idleBatch[i];
                var outcome = await EvictKeyAsync(candidate.DatabaseKey, candidate.ProjectId, candidate.DatabaseName, automatic: true, cancellationToken);
                refused = outcome is TierUploadRefused ? 1 : 0;
                results.Enqueue(new CandidateEvictResult(candidate, outcome));
            }

            return [.. results];
        }

        var nextIndex = -1;
        var workers = new Task[concurrency];
        for (var w = 0; w < concurrency; w++)
        {
            workers[w] = Task.Run(async () =>
            {
                while (Volatile.Read(ref refused) == 0)
                {
                    var index = Interlocked.Increment(ref nextIndex);
                    if (index >= take)
                    {
                        return;
                    }

                    var candidate = idleBatch[index];
                    var outcome = await EvictKeyAsync(candidate.DatabaseKey, candidate.ProjectId, candidate.DatabaseName, automatic: true, cancellationToken);
                    if (outcome is TierUploadRefused)
                    {
                        Volatile.Write(ref refused, 1);
                    }

                    results.Enqueue(new CandidateEvictResult(candidate, outcome));
                }
            }, cancellationToken);
        }

        await Task.WhenAll(workers);
        return [.. results];
    }

    private void RecordPassOutcome(
        EvictionCandidate candidate,
        TierEvictOutcome outcome,
        bool idle,
        List<string> evicted,
        ref long hotBytes,
        ref int failed,
        ref int deferred)
    {
        var succeeded = outcome switch
        {
            EvictDatabaseResponse => true,
            TierNotFound => false,
            TierEvictConflict => false,
            TierInvalidDatabase => false,
            TierDisabled => false,
            TierUploadRefused => false,
            TierStorageFailure => false,
        };
        if (succeeded)
        {
            _evictionCooldowns.TryRemove(candidate.DatabaseKey, out _);
            evicted.Add(candidate.DatabaseKey);
            hotBytes = Math.Max(0, hotBytes - candidate.Bytes);
            LogEvicted(_logger, candidate.DatabaseKey, idle ? "idle" : "hot-budget", candidate.Bytes);
        }
        else if (outcome is TierEvictConflict or TierNotFound)
        {
            RecordCooldown(candidate.DatabaseKey, isConflict: true);
            deferred++;
        }
        else if (outcome is TierUploadRefused)
        {
            RecordCooldown(candidate.DatabaseKey, isConflict: false);
            deferred++;
        }
        else
        {
            RecordCooldown(candidate.DatabaseKey, isConflict: false);
            failed++;
            LogEvictFailed(_logger, candidate.DatabaseKey, DescribeEvict(outcome));
        }
    }

    private bool IsInCooldown(string databaseKey, DateTimeOffset now) =>
        _evictionCooldowns.TryGetValue(databaseKey, out var entry) && entry.RetryAfter > now;

    private void RecordCooldown(string databaseKey, bool isConflict)
    {
        if (_evictionCooldowns.Count >= MaxCooldownEntries)
        {
            _evictionCooldowns.Clear();
        }

        var now = _timeProvider.GetUtcNow();
        _evictionCooldowns.AddOrUpdate(
            databaseKey,
            _ => new EvictionCooldown(now + (isConflict ? ConflictBaseCooldown : FailureBaseCooldown), 1),
            (_, prev) =>
            {
                var failures = now - prev.RetryAfter > FailureMaxCooldown ? 1 : Math.Min(prev.Failures + 1, 8);
                var baseDelay = isConflict ? ConflictBaseCooldown : FailureBaseCooldown;
                var maxDelay = isConflict ? ConflictMaxCooldown : FailureMaxCooldown;
                var scaledSeconds = Math.Min(maxDelay.TotalSeconds, baseDelay.TotalSeconds * Math.Pow(2, failures - 1));
                return new EvictionCooldown(now + TimeSpan.FromSeconds(scaledSeconds), failures);
            });
    }

    private static double EvictionPriority(EvictionCandidate candidate) =>
        candidate.IdleFor.TotalSeconds * Math.Log2(2d + candidate.Bytes / 1_048_576d);

    private List<EvictionCandidate> CollectCandidates()
    {
        var byKey = new Dictionary<string, EvictionCandidate>(StringComparer.Ordinal);
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        foreach (var (databaseKey, lastWriteUtc) in _engine.EnumerateDatabaseFiles())
        {
            if (TryParseDatabaseKey(databaseKey, out var projectId, out var databaseName))
            {
                var idleFor = now > lastWriteUtc ? now - lastWriteUtc : TimeSpan.Zero;
                byKey[databaseKey] = new EvictionCandidate(databaseKey, projectId, databaseName, LocalBytes(databaseKey), idleFor);
            }
        }

        foreach (var hot in _engine.ListHotDatabases())
        {
            if (!TryParseDatabaseKey(hot.DatabaseKey, out var projectId, out var databaseName))
            {
                continue;
            }

            var idleFor = _timeProvider.GetElapsedTime(hot.LastAccessTimestamp);
            if (byKey.TryGetValue(hot.DatabaseKey, out var fromFile))
            {
                byKey[hot.DatabaseKey] = fromFile with
                {
                    Bytes = Math.Max(hot.DiskBytes, fromFile.Bytes),
                    IdleFor = idleFor < fromFile.IdleFor ? idleFor : fromFile.IdleFor,
                };
            }
            else
            {
                var bytes = hot.DiskBytes > 0 ? hot.DiskBytes : LocalBytes(hot.DatabaseKey);
                byKey[hot.DatabaseKey] = new EvictionCandidate(hot.DatabaseKey, projectId, databaseName, bytes, idleFor);
            }
        }

        return [.. byKey.Values];
    }

    public static string DescribeEvict(TierEvictOutcome outcome) => outcome switch
    {
        EvictDatabaseResponse response => $"evicted to {response.S3Key}",
        TierNotFound missing => missing.Message,
        TierEvictConflict conflict => conflict.Message,
        TierInvalidDatabase invalid => invalid.Message,
        TierDisabled disabled => disabled.Message,
        TierUploadRefused => ObjectUploads.RefusedMessage,
        TierStorageFailure failure => failure.Message,
    };

    private async ValueTask<PeerConfirmationOutcome> ConfirmPeersAsync(string databaseKey, CancellationToken cancellationToken) =>
        Volatile.Read(ref _peerCatchUpChecker) is { } checker
            ? await checker(databaseKey, cancellationToken)
            : new PeersConfirmed(long.MaxValue);

    private static TierEvictConflict PeersBehind(string databaseKey, string reason) =>
        new(databaseKey, $"{PeersBehindMessage} {reason}");

    private static TierEvictConflict PeersBehind(string databaseKey, PeerConfirmationOutcome confirmation) =>
        PeersBehind(databaseKey, confirmation switch
        {
            PeersConfirmed confirmed => $"Peers confirmed seq {confirmed.ThroughSeq}.",
            PeersUnconfirmed unconfirmed => unconfirmed.Reason,
        });

    private async ValueTask<TierEvictOutcome> EvictKeyAsync(
        string databaseKey,
        string projectId,
        string databaseName,
        bool automatic,
        CancellationToken cancellationToken)
    {
        if (!IsEnabled)
        {
            return new TierDisabled("Tiered storage is disabled; configure TS_S3_* and TS_TIERED_ENABLED.");
        }

        if (ValidateDatabaseKey(databaseKey) is { } invalid)
        {
            return invalid;
        }

        if (_livePins.HasConsistencyState(databaseKey))
        {
            return new TierEvictConflict(databaseKey, ConsistencyMessage);
        }

        if (_engine.HasParkedBacklog(databaseKey))
        {
            return new TierEvictConflict(databaseKey, ParkedBacklogMessage);
        }

        var confirmation = await ConfirmPeersAsync(databaseKey, cancellationToken);
        var confirmedThrough = confirmation switch
        {
            PeersConfirmed confirmed => confirmed.ThroughSeq,
            PeersUnconfirmed => -1L,
        };
        if (confirmedThrough < 0)
        {
            return PeersBehind(databaseKey, confirmation);
        }

        if (!automatic && _livePins.IsHeld(databaseKey))
        {
            var started = _timeProvider.GetTimestamp();
            while (_livePins.IsHeld(databaseKey))
            {
                var remaining = OutboxHoldWaitBudget - _timeProvider.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero)
                {
                    return new TierEvictConflict(databaseKey, OutboxHeldMessage);
                }

                var delay = remaining < OutboxHoldPollInterval ? remaining : OutboxHoldPollInterval;
                await Task.Delay(delay, _timeProvider, cancellationToken);
            }
        }

        using var lease = await _snapshotGates.AcquireAsync(databaseKey, cancellationToken);
        EvictDatabaseResponse? response = null;
        TierEvictOutcome? uploadFailure = null;
        ReadManifestOutcome? priorManifest = null;
        var evicted = await _engine.EvictDatabaseAsync(
            databaseKey,
            async (rawPath, meta, ct) =>
            {
                if (_livePins.IsHeld(databaseKey))
                {
                    uploadFailure = new TierEvictConflict(databaseKey, OutboxHeldMessage);
                    return new StorageFailure(OutboxHeldMessage);
                }

                if (_livePins.IsPinned(databaseKey))
                {
                    var reason = _livePins.HasConsistencyState(databaseKey) ? ConsistencyMessage : PinnedMessage;
                    uploadFailure = new TierEvictConflict(databaseKey, reason);
                    return new StorageFailure(reason);
                }

                if (meta.LastSeq > confirmedThrough)
                {
                    uploadFailure = PeersBehind(databaseKey, $"Seq {meta.LastSeq} was written after peers confirmed seq {confirmedThrough}.");
                    return new StorageFailure(PeersBehindMessage);
                }

                var uploaded = await UploadSnapshotForEvictionAsync(
                    databaseKey, projectId, databaseName, rawPath, meta.LastSeq, meta.MaxHlc, meta.RestoreEpoch, priorManifest, ct);
                var ok = uploaded switch
                {
                    EvictDatabaseResponse done => done,
                    TierNotFound => null,
                    TierEvictConflict => null,
                    TierInvalidDatabase => null,
                    TierDisabled => null,
                    TierUploadRefused => null,
                    TierStorageFailure => null,
                };
                if (ok is not null)
                {
                    response = ok;
                    return new EvictUploadVerified(ok.S3Key, ok.CompressedBytes);
                }

                uploadFailure = uploaded;
                return new StorageFailure(DescribeEvict(uploaded));
            },
            computeHash: false,
            tryReuseCold: async (meta, ct) =>
            {
                if (_livePins.IsHeld(databaseKey))
                {
                    uploadFailure = new TierEvictConflict(databaseKey, OutboxHeldMessage);
                    return new StorageFailure(OutboxHeldMessage);
                }

                if (_livePins.IsPinned(databaseKey))
                {
                    var reason = _livePins.HasConsistencyState(databaseKey) ? ConsistencyMessage : PinnedMessage;
                    uploadFailure = new TierEvictConflict(databaseKey, reason);
                    return new StorageFailure(reason);
                }

                if (meta.LastSeq > confirmedThrough)
                {
                    uploadFailure = PeersBehind(databaseKey, $"Seq {meta.LastSeq} was written after peers confirmed seq {confirmedThrough}.");
                    return new StorageFailure(PeersBehindMessage);
                }

                var reused = await TryReuseColdSnapshotAsync(
                    databaseKey, projectId, databaseName, meta.LastSeq, meta.MaxHlc, meta.RestoreEpoch, ct);
                return reused switch
                {
                    EvictDatabaseResponse done => RecordReused(done),
                    ColdReuseSkipped skipped => RecordReuseMiss(skipped),
                    TierEvictConflict conflict => FailReuse(conflict, conflict.Message),
                    TierStorageFailure failure => FailReuse(failure, failure.Message),
                };

                EvictReuseOutcome RecordReused(EvictDatabaseResponse done)
                {
                    response = done;
                    return new EvictUploadVerified(done.S3Key, done.CompressedBytes);
                }

                EvictReuseOutcome RecordReuseMiss(ColdReuseSkipped skipped)
                {
                    priorManifest = skipped.Manifest;
                    return new EvictReuseMiss();
                }

                EvictReuseOutcome FailReuse(TierEvictOutcome reason, string detail)
                {
                    uploadFailure = reason;
                    return new StorageFailure(detail);
                }
            },
            cancellationToken);

        return evicted switch
        {
            DatabaseEvicted when response is not null => FinishEviction(databaseKey, response),
            DatabaseEvicted => new TierStorageFailure("Eviction succeeded without recording snapshot metadata."),
            EvictBusy busy => new TierEvictConflict(databaseKey, $"Database has {busy.ActiveReaders} active reader(s); retry eviction."),
            EvictSkipped => await DescribeMissingLocalAsync(databaseKey, cancellationToken),
            StorageFailure failure => await RevertIfUploadedAsync(databaseKey, response is not null, uploadFailure ?? new TierStorageFailure(failure.Detail), cancellationToken),
        };
    }

    private async ValueTask<TierEvictOutcome> DescribeMissingLocalAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var cold = await _store.GetLocalColdAsync(databaseKey, cancellationToken);
        return cold switch
        {
            TierColdLocal => new TierEvictConflict(databaseKey, "Database is already cold."),
            TierNotColdLocal => new TierNotFound(databaseKey, "Database has no local data to evict."),
            TierStorageFailure failure => failure,
        };
    }

    private readonly union RestoreEpochReadOutcome(long, TierStorageFailure);

    private async ValueTask<RestoreEpochReadOutcome> ReadRestoreEpochAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var epoch = await _backups.GetAuthoritativeEpochAsync(databaseKey, cancellationToken);
        return epoch switch
        {
            long value => value,
            BackupStorageFailure failure => new TierStorageFailure($"Reading the restore epoch failed: {failure.Message}"),
        };
    }

    private async ValueTask<TierEvictOutcome> RevertIfUploadedAsync(
        string databaseKey,
        bool markedCold,
        TierEvictOutcome reason,
        CancellationToken cancellationToken)
    {
        if (markedCold)
        {
            await MarkHotLoggedAsync(databaseKey, cancellationToken);
        }

        return reason;
    }

    private EvictDatabaseResponse FinishEviction(string databaseKey, EvictDatabaseResponse response)
    {
        _evictionCooldowns.TryRemove(databaseKey, out _);
        Volatile.Read(ref _evictedListener)?.Invoke(databaseKey);
        return response;
    }

    private DatabaseStorageStatus BuildStatus(
        string databaseKey,
        string projectId,
        string databaseName,
        string tier,
        long localBytes,
        long lastSeq,
        long maxHlc,
        DatabaseStorageState? known,
        long restoreEpoch) => new(
        databaseKey,
        projectId,
        databaseName,
        tier,
        IsEnabled,
        localBytes,
        lastSeq,
        maxHlc,
        known?.RawBytes ?? 0,
        known?.CompressedBytes ?? 0,
        known?.RawSha256,
        known?.S3Key,
        known?.LastEvictedAt,
        known?.LastEvictedNode,
        restoreEpoch);

    private static long FileLength(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    [LoggerMessage(EventId = 7410, Level = LogLevel.Information, Message = "Evicted {DatabaseKey} to cold storage ({Reason}, {Bytes} local bytes)")]
    private static partial void LogEvicted(ILogger logger, string databaseKey, string reason, long bytes);

    [LoggerMessage(EventId = 7411, Level = LogLevel.Warning, Message = "Eviction of {DatabaseKey} skipped: {Reason}")]
    private static partial void LogEvictFailed(ILogger logger, string databaseKey, string reason);

    private readonly record struct EvictionCandidate(
        string DatabaseKey,
        string ProjectId,
        string DatabaseName,
        long Bytes,
        TimeSpan IdleFor);
}
