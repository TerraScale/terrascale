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
            var backups = app.Services.GetRequiredService<BackupService>();
            var backupStore = app.Services.GetRequiredService<BackupStore>();
            var coordinator = app.Services.GetRequiredService<ReplicationCoordinator>();

            engine.SetColdHydrator((databaseKey, destinationPath, ct) => HydrateAsync(tiering, databaseKey, destinationPath, ct));
            var openedSub = engine.AddDatabaseOpenedListener(opened => tiering.NoteAccess(opened.DatabaseKey));
            var remoteSub = engine.AddRemoteApplyListener(batch => SyncRemoteRestoreEpochs(backupStore, batch));
            backups.UseRestoreApplier((databaseKey, rawPath, ct) => ApplyRestoreAsync(engine, backupStore, databaseKey, rawPath, ct));
            coordinator.SetColdDatabaseChecker(tiering.IsCold);
            coordinator.SetRestoreEpochChecker(backupStore.GetCachedRestoreEpoch);

            app.Lifetime.ApplicationStopping.Register(() =>
            {
                openedSub.Dispose();
                remoteSub.Dispose();
            });
            return app;
        }
    }

    private static async ValueTask<HydrateDbOutcome> HydrateAsync(
        TieredStorageService tiering,
        string databaseKey,
        string destinationPath,
        CancellationToken cancellationToken)
    {
        if (!tiering.IsEnabled || !tiering.IsCold(databaseKey))
        {
            return new DbNotInColdStore(databaseKey);
        }

        var outcome = await tiering.HydrateUnderEngineLockAsync(databaseKey, destinationPath, cancellationToken);
        return outcome switch
        {
            TierHydrated hydrated => new DbHydrated(hydrated.DatabaseKey, hydrated.RawBytes),
            TierAlreadyHot hot => new DbHydrated(hot.DatabaseKey, tiering.LocalBytes(hot.DatabaseKey)),
            TierNotInColdStore => new DbNotInColdStore(databaseKey),
            TierDisabled => new DbNotInColdStore(databaseKey),
            TierSnapshotCorrupt corrupt => new StorageFailure($"Cold snapshot corrupt for '{databaseKey}': {corrupt.Reason}"),
            TierSnapshotStale stale => new StorageFailure($"Cold snapshot stale for '{databaseKey}' (manifest epoch {stale.ManifestEpoch} < current {stale.CurrentEpoch})."),
            TierStorageFailure failure => new StorageFailure(failure.Message),
        };
    }

    private static async ValueTask<BackupApplyOutcome> ApplyRestoreAsync(
        DocumentEngine engine,
        BackupStore backupStore,
        string databaseKey,
        string rawPath,
        CancellationToken cancellationToken)
    {
        var nextEpoch = backupStore.GetCachedRestoreEpoch(databaseKey) + 1;
        var outcome = await engine.RestoreFromBackupAsync(databaseKey, rawPath, nextEpoch, cancellationToken);
        return outcome switch
        {
            DatabaseRestored restored => new BackupRestoreApplied(restored.DatabaseKey, restored.LastSeq, restored.MaxHlc),
            RestoreBusy busy => new BackupConflict($"Database '{busy.DatabaseKey}' has {busy.ActiveReaders} active reader(s); retry restore."),
            StorageFailure failure => new BackupStorageFailure(failure.Detail),
        };
    }

    private static void SyncRemoteRestoreEpochs(BackupStore backupStore, CommittedOpBatch batch)
    {
        if (!string.Equals(batch.DatabaseKey, SystemStore.SystemDb, StringComparison.Ordinal))
        {
            return;
        }

        foreach (var entry in batch.Entries)
        {
            if (!string.Equals(entry.Collection, BackupStore.RestoreEpochsCollection, StringComparison.Ordinal) || string.IsNullOrEmpty(entry.Payload))
            {
                continue;
            }

            try
            {
                using var doc = JsonDocument.Parse(entry.Payload);
                var root = doc.RootElement;
                if (root.TryGetProperty("data", out var data)
                    && data.TryGetProperty("database_key", out var keyEl)
                    && keyEl.GetString() is { Length: > 0 } dbKey
                    && data.TryGetProperty("epoch", out var epochEl)
                    && epochEl.TryGetInt64(out var epoch))
                {
                    backupStore.UpdateCachedRestoreEpoch(dbKey, epoch);
                }
            }
            catch (JsonException)
            {
            }
        }
    }
}
