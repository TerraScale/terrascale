using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Backups;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Features.Tiering;
using TerraScale.Storage;

namespace TerraScale.Server.Infrastructure;

public static class EngineTieringWiring
{
    public static void GuardUntilWired(DocumentEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        engine.SetColdHydrator(static (databaseKey, _, _) => ValueTask.FromResult<HydrateDbOutcome>(
            PlatformStorage.IsPlatformEngineKey(databaseKey)
                ? new DbNotInColdStore(databaseKey)
                : new StorageFailure($"Database '{databaseKey}' cannot be opened before tiered storage is wired at startup.")));
    }

    public static void Wire(
        DocumentEngine engine,
        TieredStorageService tiering,
        BackupStore backupStore,
        ReplicationCoordinator coordinator,
        SystemStore systemStore,
        CancellationToken stopping)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(systemStore);
        ArgumentNullException.ThrowIfNull(tiering);
        ArgumentNullException.ThrowIfNull(backupStore);
        ArgumentNullException.ThrowIfNull(coordinator);

        engine.SetColdHydrator(
            (databaseKey, destinationPath, ct) => HydrateAsync(tiering, databaseKey, destinationPath, null, null, ct),
            (hydrated, ct) => tiering.MarkHydratedHotAsync(hydrated.DatabaseKey, ct));
        engine.SetColdReader((key, request, ct) => tiering.ReadColdAsync(coordinator, key, request, ct));
        engine.AddRemoteApplyListener(batch => SyncRemoteSystemState(backupStore, tiering, coordinator, batch, stopping));
        engine.AddDatabaseDeletedListener(deleted => backupStore.ForgetCachedRestoreEpoch(deleted.DatabaseKey));
        engine.AddLocalCommitListener(coordinator.Uses(systemStore).NoteCommit);
        engine.AddDatabaseOpenedListener(coordinator.Uses(systemStore).NoteOpened);
        coordinator.SetColdDatabaseChecker((databaseKey, ct) => CheckLocalColdAsync(tiering, databaseKey, ct));
        coordinator.SetDatabaseRecordChecker((databaseKey, ct) => CheckRecordedAsync(systemStore, databaseKey, ct));
        coordinator.SetUnusedChecker((databaseKey, ct) => DatabaseTraces.CheckUnusedAsync(databaseKey, systemStore, backupStore, tiering, ct));
        engine.SetNewFileGuard(coordinator.CheckMayMakeFileAsync);
        coordinator.SetRestoreEpochChecker((databaseKey, ct) => ReadAuthoritativeEpochAsync(backupStore, databaseKey, ct));
        coordinator.SetRestoreAdoptedListener((databaseKey, ct) => tiering.MarkHydratedHotAsync(databaseKey, ct));
        coordinator.SetColdLister((after, ct) => ListLocalColdAsync(tiering, after, ct));
        tiering.SetEvictedListener(coordinator.NoteEvicted);
        tiering.SetPeerCatchUpChecker(coordinator.ConfirmPeersHoldAsync);
        tiering.SetClusterCopies(coordinator);
    }

    private static async ValueTask<ColdListOutcome> ListLocalColdAsync(TieredStorageService tiering, string? afterDatabaseKey, CancellationToken cancellationToken)
    {
        var listed = await tiering.ListLocalColdPageAsync(afterDatabaseKey, ReplicationCoordinator.ColdListPage, cancellationToken);
        return listed switch
        {
            IReadOnlyList<DatabaseStorageState> states => ToColdStates(states),
            TierStorageFailure failure => new StorageFailure(failure.Message),
        };
    }

    private static ColdListOutcome ToColdStates(IReadOnlyList<DatabaseStorageState> states)
    {
        var cold = new List<ColdDatabaseState>(states.Count);
        for (var i = 0; i < states.Count; i++)
        {
            if (PlatformStorage.IsPlatformEngineKey(states[i].DatabaseKey))
            {
                continue;
            }

            cold.Add(new ColdDatabaseState(states[i].DatabaseKey, states[i].LastSeq, states[i].MaxHlc, states[i].RestoreEpoch));
        }

        return (IReadOnlyList<ColdDatabaseState>)cold;
    }

    internal static async ValueTask<HydrateDbOutcome> HydrateAsync(
        TieredStorageService tiering,
        string databaseKey,
        string destinationPath,
        Action<TierHydrateOutcome>? observe,
        DiskPace? pace,
        CancellationToken cancellationToken)
    {
        if (PlatformStorage.IsPlatformEngineKey(databaseKey))
        {
            return new DbNotInColdStore(databaseKey);
        }

        var state = await tiering.GetStateAsync(databaseKey, cancellationToken);
        if (state is TierStorageFailure stateFailure)
        {
            return new StorageFailure($"Reading the storage tier of '{databaseKey}' failed: {stateFailure.Message}");
        }

        var coldRecorded = state is DatabaseStorageState { Tier: StorageTier.Cold };
        var outcome = await tiering.HydrateUnderEngineLockAsync(databaseKey, destinationPath, pace, cancellationToken);
        if (coldRecorded && outcome is TierNotInColdStore)
        {
            outcome = new TierSnapshotCorrupt(databaseKey, "The recorded cold snapshot manifest is missing.");
        }

        observe?.Invoke(outcome);
        return outcome switch
        {
            TierHydrated hydrated => new DbHydrated(hydrated.DatabaseKey, hydrated.RawBytes) { RestoreEpoch = hydrated.RestoreEpoch },
            TierAlreadyHot hot => new DbHydrated(hot.DatabaseKey, new FileInfo(hot.Path).Length),
            TierNotInColdStore => new DbNotInColdStore(databaseKey),
            TierDisabled when coldRecorded => new StorageFailure($"Database '{databaseKey}' is recorded as cold but tiered storage is disabled on this node; configure object storage and TS_TIERED_ENABLED before serving it."),
            TierDisabled => new DbNotInColdStore(databaseKey),
            TierSnapshotCorrupt corrupt => new StorageFailure($"Cold snapshot corrupt for '{databaseKey}': {corrupt.Reason}"),
            TierSnapshotStale stale => new StorageFailure($"Cold snapshot stale for '{databaseKey}' (manifest epoch {stale.ManifestEpoch} < current {stale.CurrentEpoch})."),
            TierTombstoned => new DbNotInColdStore(databaseKey),
            TierStorageFailure failure => new StorageFailure(failure.Message),
        };
    }

    private static async ValueTask<LocalColdOutcome> CheckLocalColdAsync(
        TieredStorageService tiering,
        string databaseKey,
        CancellationToken cancellationToken)
    {
        if (PlatformStorage.IsPlatformEngineKey(databaseKey))
        {
            return new LocalNotCold(databaseKey);
        }

        var cold = await tiering.GetLocalColdAsync(databaseKey, cancellationToken);
        return cold switch
        {
            TierColdLocal found => new LocalColdDatabase(found.DatabaseKey, found.RestoreEpoch, found.LastSeq, found.MaxHlc),
            TierNotColdLocal missing => new LocalNotCold(missing.DatabaseKey),
            TierStorageFailure failure => new StorageFailure(failure.Message),
        };
    }

    private static async ValueTask<DatabaseRecordOutcome> CheckRecordedAsync(SystemStore systemStore, string databaseKey, CancellationToken cancellationToken)
    {
        if (!TieredStorageService.TryParseDatabaseKey(databaseKey, out var projectId, out var databaseName))
        {
            return new DatabaseUnrecorded(databaseKey);
        }

        var lookup = await systemStore.GetDatabaseByNameAsync(projectId, databaseName, cancellationToken);
        return lookup switch
        {
            DatabaseInfo info => new DatabaseRecorded(databaseKey, info.Id, info.Regions, Features.Databases.SchemaVersions.SchemaRolloutService.IsCatalogPending(info) && info.Use is not DatabaseUse.Used, info.Use is DatabaseUse.Unused),
            SystemNotFound => new DatabaseUnrecorded(databaseKey),
            SystemStorageError failure => new StorageFailure(failure.Message),
        };
    }

    private static async ValueTask<PeerCursorOutcome> ReadAuthoritativeEpochAsync(
        BackupStore backupStore,
        string databaseKey,
        CancellationToken cancellationToken)
    {
        if (PlatformStorage.IsPlatformEngineKey(databaseKey))
        {
            return 0L;
        }

        var epoch = await backupStore.GetAuthoritativeEpochAsync(databaseKey, cancellationToken);
        return epoch switch
        {
            long value => value,
            BackupStorageFailure failure => new StorageFailure(failure.Message),
        };
    }

    private static void SyncRemoteSystemState(
        BackupStore backupStore,
        TieredStorageService tiering,
        ReplicationCoordinator coordinator,
        CommittedOpBatch batch,
        CancellationToken stopping)
    {
        if (!string.Equals(batch.DatabaseKey, SystemStore.SystemDb, StringComparison.Ordinal))
        {
            return;
        }

        foreach (var entry in batch.Entries)
        {
            if ((string.Equals(entry.Collection, TieredStorageStore.Collection, StringComparison.Ordinal)
                    || string.Equals(entry.Collection, TieredStorageStore.LegacyCollection, StringComparison.Ordinal))
                && entry.DocId is { Length: > 0 } stateKey)
            {
                tiering.InvalidateState(stateKey);
                continue;
            }

            if (string.Equals(entry.Collection, "projects", StringComparison.Ordinal)
                && string.Equals(entry.Kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal)
                && entry.DocId is { Length: > 0 } deletedProject)
            {
                tiering.OnRemoteProjectDeleted(deletedProject);
                backupStore.ForgetProjectEpochs(deletedProject);
                continue;
            }

            if (!string.Equals(entry.Collection, BackupStore.RestoreEpochsCollection, StringComparison.Ordinal))
            {
                continue;
            }

            if (string.Equals(entry.Kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal))
            {
                if (entry.DocId is { Length: > 0 } deletedKey)
                {
                    backupStore.ForgetCachedRestoreEpoch(deletedKey);
                }

                continue;
            }

            if (ParseEpoch(entry.Payload) is { } parsed)
            {
                if (parsed.RestoredHlc > 0 && parsed.RestoredHlc <= coordinator.KnownDeletionHlc(parsed.DatabaseKey))
                {
                    backupStore.ForgetCachedRestoreEpoch(parsed.DatabaseKey);
                    continue;
                }

                backupStore.UpdateCachedRestoreEpoch(parsed.DatabaseKey, parsed.Epoch);
                coordinator.ForgetOutdatedCopies(parsed.DatabaseKey);
                coordinator.NoteAuthoritativeRestoreEpoch(parsed.DatabaseKey, parsed.Epoch, parsed.RestoredByNode);
                ResolveEpochTie(backupStore, coordinator, backupStore.ObserveRemoteEpoch(parsed), stopping);
            }
            else if (entry.DocId is { Length: > 0 } unparsedKey)
            {
                backupStore.ForgetCachedRestoreEpoch(unparsedKey);
            }
        }
    }

    private static void ResolveEpochTie(BackupStore backupStore, ReplicationCoordinator coordinator, RestoreEpochTie tie, CancellationToken stopping)
    {
        Func<Task>? work = tie switch
        {
            EpochTieNone => null,
            EpochTieWon won => async () => await backupStore.ReassertEpochAsync(won.Ours, stopping),
            EpochTieLost lost when lost.Winner.RestoredByNode is { Length: > 0 } winner =>
                BeginTieAdoption(coordinator, lost.Winner, winner, stopping),
            EpochTieLost lost => () =>
            {
                coordinator.RequestCatchUp(lost.Winner.DatabaseKey);
                return Task.CompletedTask;
            },
        };
        if (work is not null)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await work();
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested)
                {
                }
            }, CancellationToken.None);
        }
    }

    private static Func<Task> BeginTieAdoption(ReplicationCoordinator coordinator, RestoreEpochInfo winner, string winnerNode, CancellationToken stopping)
    {
        coordinator.BeginTieAdoption(winner.DatabaseKey, new PendingTieWinner(winner.Epoch, winnerNode, winner.RestoredHlc));
        return async () => await coordinator.AdoptRestoreTieWinnerAsync(winnerNode, winner.DatabaseKey, winner.Epoch, winner.RestoredHlc, stopping, registerPending: false);
    }

    private static RestoreEpochInfo? ParseEpoch(string? payload)
    {
        if (string.IsNullOrEmpty(payload))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            if (!root.TryGetProperty("data", out var data)
                || !data.TryGetProperty("database_key", out var keyEl)
                || keyEl.ValueKind != JsonValueKind.String
                || keyEl.GetString() is not { Length: > 0 } dbKey
                || !data.TryGetProperty("epoch", out var epochEl)
                || !epochEl.TryGetInt64(out var epoch))
            {
                return null;
            }

            var hlc = data.TryGetProperty("restored_hlc", out var hlcEl) && hlcEl.TryGetInt64(out var parsedHlc) ? parsedHlc : 0;
            var node = data.TryGetProperty("restored_by_node", out var nodeEl) && nodeEl.ValueKind == JsonValueKind.String ? nodeEl.GetString() : null;
            var backupId = data.TryGetProperty("backup_id", out var backupEl) && backupEl.ValueKind == JsonValueKind.String ? backupEl.GetString() : null;
            return new RestoreEpochInfo(dbKey, epoch, backupId, node, hlc, null);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
