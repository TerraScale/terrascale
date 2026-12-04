using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Backups;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Features.Tiering;

namespace TerraScale.Server.Infrastructure;

public static class EngineTieringWiring
{
    extension(WebApplication app)
    {
        public WebApplication WireTerraScaleEngineTiering()
        {
            var engine = app.Services.GetRequiredService<DocumentEngine>();
            var tiering = app.Services.GetRequiredService<TieredStorageService>();
            var backupStore = app.Services.GetRequiredService<BackupStore>();
            var coordinator = app.Services.GetRequiredService<ReplicationCoordinator>();

            engine.SetColdHydrator(
                (databaseKey, destinationPath, ct) => HydrateAsync(tiering, databaseKey, destinationPath, ct),
                (hydrated, ct) => tiering.MarkHydratedHotAsync(hydrated.DatabaseKey, ct));
            var remoteSub = engine.AddRemoteApplyListener(batch => SyncRemoteSystemState(backupStore, tiering, batch));
            coordinator.SetColdDatabaseChecker((databaseKey, ct) => CheckLocalColdAsync(tiering, databaseKey, ct));
            coordinator.SetRestoreEpochChecker((databaseKey, ct) => ReadAuthoritativeEpochAsync(backupStore, databaseKey, ct));
            coordinator.SetRestoreAdoptedListener((databaseKey, ct) => tiering.MarkHydratedHotAsync(databaseKey, ct));
            tiering.SetEvictedListener(coordinator.ForgetDatabase);

            app.Lifetime.ApplicationStopping.Register(() =>
            {
                remoteSub.Dispose();
                tiering.SetEvictedListener(null);
                engine.SetColdHydrator(null);
            });
            return app;
        }
    }

    public static async ValueTask<HydrateDbOutcome> HydrateAsync(
        TieredStorageService tiering,
        string databaseKey,
        string destinationPath,
        CancellationToken cancellationToken)
    {
        if (!tiering.IsEnabled || string.Equals(databaseKey, SystemStore.SystemDb, StringComparison.Ordinal))
        {
            return new DbNotInColdStore(databaseKey);
        }

        var state = await tiering.GetStateAsync(databaseKey, cancellationToken);
        return state switch
        {
            DatabaseStorageState { Tier: StorageTier.Cold } => await HydrateFromColdStoreAsync(tiering, databaseKey, destinationPath, coldRecorded: true, cancellationToken),
            DatabaseStorageState => new DbNotInColdStore(databaseKey),
            TierStateMissing => await HydrateFromColdStoreAsync(tiering, databaseKey, destinationPath, coldRecorded: false, cancellationToken),
            TierStorageFailure failure => new StorageFailure($"Reading the storage tier of '{databaseKey}' failed: {failure.Message}"),
        };
    }

    private static async ValueTask<HydrateDbOutcome> HydrateFromColdStoreAsync(
        TieredStorageService tiering,
        string databaseKey,
        string destinationPath,
        bool coldRecorded,
        CancellationToken cancellationToken)
    {
        var outcome = await tiering.HydrateUnderEngineLockAsync(databaseKey, destinationPath, cancellationToken);
        return outcome switch
        {
            TierHydrated hydrated => new DbHydrated(hydrated.DatabaseKey, hydrated.RawBytes),
            TierAlreadyHot hot => new DbHydrated(hot.DatabaseKey, new FileInfo(hot.Path).Length),
            TierNotInColdStore when coldRecorded => new StorageFailure($"Database '{databaseKey}' is recorded as cold but its snapshot manifest is missing."),
            TierNotInColdStore => new DbNotInColdStore(databaseKey),
            TierDisabled => new DbNotInColdStore(databaseKey),
            TierSnapshotCorrupt corrupt => new StorageFailure($"Cold snapshot corrupt for '{databaseKey}': {corrupt.Reason}"),
            TierSnapshotStale stale => new StorageFailure($"Cold snapshot stale for '{databaseKey}' (manifest epoch {stale.ManifestEpoch} < current {stale.CurrentEpoch})."),
            TierStorageFailure failure => new StorageFailure(failure.Message),
        };
    }

    private static async ValueTask<LocalColdOutcome> CheckLocalColdAsync(
        TieredStorageService tiering,
        string databaseKey,
        CancellationToken cancellationToken)
    {
        var cold = await tiering.GetLocalColdAsync(databaseKey, cancellationToken);
        return cold switch
        {
            TierColdLocal found => new LocalColdDatabase(found.DatabaseKey, found.RestoreEpoch),
            TierNotColdLocal missing => new LocalNotCold(missing.DatabaseKey),
            TierStorageFailure failure => new StorageFailure(failure.Message),
        };
    }

    private static async ValueTask<PeerCursorOutcome> ReadAuthoritativeEpochAsync(
        BackupStore backupStore,
        string databaseKey,
        CancellationToken cancellationToken)
    {
        if (string.Equals(databaseKey, SystemStore.SystemDb, StringComparison.Ordinal))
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

    private static void SyncRemoteSystemState(BackupStore backupStore, TieredStorageService tiering, CommittedOpBatch batch)
    {
        if (!string.Equals(batch.DatabaseKey, SystemStore.SystemDb, StringComparison.Ordinal))
        {
            return;
        }

        foreach (var entry in batch.Entries)
        {
            if (string.Equals(entry.Collection, TieredStorageStore.Collection, StringComparison.Ordinal) && entry.DocId is { Length: > 0 } stateKey)
            {
                tiering.InvalidateState(stateKey);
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
                backupStore.UpdateCachedRestoreEpoch(parsed.DatabaseKey, parsed.Epoch);
            }
            else if (entry.DocId is { Length: > 0 } unparsedKey)
            {
                backupStore.ForgetCachedRestoreEpoch(unparsedKey);
            }
        }
    }

    private static (string DatabaseKey, long Epoch)? ParseEpoch(string? payload)
    {
        if (string.IsNullOrEmpty(payload))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            return root.TryGetProperty("data", out var data)
                && data.TryGetProperty("database_key", out var keyEl)
                && keyEl.GetString() is { Length: > 0 } dbKey
                && data.TryGetProperty("epoch", out var epochEl)
                && epochEl.TryGetInt64(out var epoch)
                    ? (dbKey, epoch)
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
