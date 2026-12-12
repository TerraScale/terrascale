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
}

public sealed partial class TieredStorageService
{
    private const string ProjectKeyPrefix = "p_";

    public static readonly TimeSpan MinimumHotResidency = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan OutboxHoldWaitBudget = TimeSpan.FromMilliseconds(200);

    private static readonly TimeSpan OutboxHoldPollInterval = TimeSpan.FromMilliseconds(5);

    private const string PeersBehindMessage = "Peers have not caught up with this database yet; eviction deferred.";

    public const string PinnedMessage = "Live queries are open on this database; retry the eviction once they close.";

    public const string OutboxHeldMessage = "Webhook deliveries are still being recorded for this database; retry the eviction once they are recorded.";

    public static bool TryParseDatabaseKey(string databaseKey, out string projectId, out string databaseName)
    {
        projectId = string.Empty;
        databaseName = string.Empty;
        if (!databaseKey.StartsWith(ProjectKeyPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var rest = databaseKey[ProjectKeyPrefix.Length..];
        var separator = rest.IndexOf('_', StringComparison.Ordinal);
        if (separator <= 0 || separator == rest.Length - 1)
        {
            return false;
        }

        var parsedProject = rest[..separator];
        var parsedName = rest[(separator + 1)..];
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
        return FileLength(path) + FileLength($"{path}-wal") + FileLength($"{path}-shm");
    }

    public const string SystemDatabaseProtectedMessage = "The internal system database cannot be evicted to cold storage.";

    public ValueTask<TierEvictOutcome> EvictDatabaseNowAsync(string projectId, string databaseName, CancellationToken cancellationToken) =>
        PlatformIdentity.IsSystemDatabase(projectId, databaseName)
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

        var candidates = CollectCandidates();
        var hotBefore = candidates.Sum(static c => c.Bytes);
        var hotBytes = hotBefore;
        var evicted = new List<string>();
        var failed = 0;
        var deferred = 0;
        var scanned = candidates.Count;
        candidates.RemoveAll(candidate => candidate.IdleFor < _config.IdleAfter
            && (hotBefore <= _config.HotMaxBytes || candidate.IdleFor < MinimumHotResidency));
        if (hotBefore > _config.HotMaxBytes)
        {
            candidates.Sort(static (a, b) => EvictionPriority(b).CompareTo(EvictionPriority(a)));
        }
        else
        {
            candidates.Sort(static (a, b) => b.IdleFor.CompareTo(a.IdleFor));
        }
        foreach (var candidate in candidates)
        {
            var idle = candidate.IdleFor >= _config.IdleAfter;
            var overBudget = hotBytes > _config.HotMaxBytes && candidate.IdleFor >= MinimumHotResidency;
            if (!idle && !overBudget)
            {
                continue;
            }

            if (_livePins.IsPinned(candidate.DatabaseKey))
            {
                deferred++;
                continue;
            }

            var outcome = await EvictKeyAsync(candidate.DatabaseKey, candidate.ProjectId, candidate.DatabaseName, automatic: true, cancellationToken);
            var succeeded = outcome switch
            {
                EvictDatabaseResponse => true,
                TierNotFound => false,
                TierEvictConflict => false,
                TierInvalidDatabase => false,
                TierDisabled => false,
                TierStorageFailure => false,
            };
            if (succeeded)
            {
                evicted.Add(candidate.DatabaseKey);
                hotBytes -= candidate.Bytes;
                LogEvicted(_logger, candidate.DatabaseKey, idle ? "idle" : "hot-budget", candidate.Bytes);
            }
            else if (outcome is TierEvictConflict or TierNotFound)
            {
                deferred++;
            }
            else
            {
                failed++;
                LogEvictFailed(_logger, candidate.DatabaseKey, DescribeEvict(outcome));
            }
        }

        return new TierEvictionPassResult(scanned, evicted.Count, failed, hotBefore, hotBytes, evicted) { Deferred = deferred };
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
            var bytes = Math.Max(hot.DiskBytes, LocalBytes(hot.DatabaseKey));
            byKey[hot.DatabaseKey] = byKey.TryGetValue(hot.DatabaseKey, out var fromFile)
                ? fromFile with { Bytes = Math.Max(bytes, fromFile.Bytes), IdleFor = idleFor < fromFile.IdleFor ? idleFor : fromFile.IdleFor }
                : new EvictionCandidate(hot.DatabaseKey, projectId, databaseName, bytes, idleFor);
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
                    uploadFailure = new TierEvictConflict(databaseKey, PinnedMessage);
                    return new StorageFailure(PinnedMessage);
                }

                if (meta.LastSeq > confirmedThrough)
                {
                    uploadFailure = PeersBehind(databaseKey, $"Seq {meta.LastSeq} was written after peers confirmed seq {confirmedThrough}.");
                    return new StorageFailure(PeersBehindMessage);
                }

                var uploaded = await UploadSnapshotForEvictionAsync(
                    databaseKey, projectId, databaseName, rawPath, meta.LastSeq, meta.MaxHlc, meta.RestoreEpoch, ct);
                var ok = uploaded switch
                {
                    EvictDatabaseResponse done => done,
                    TierNotFound => null,
                    TierEvictConflict => null,
                    TierInvalidDatabase => null,
                    TierDisabled => null,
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
