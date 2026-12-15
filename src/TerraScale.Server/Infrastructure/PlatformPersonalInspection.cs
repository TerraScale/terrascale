using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Backups;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Tiering;
using static TerraScale.Server.Features.DashboardPreferences.DashboardPreferencesSchema;

namespace TerraScale.Server.Infrastructure;

public sealed partial class PlatformMigrator
{
    private const string PersonalStep = "personal";

    internal async ValueTask<MigrationOutcome> InspectPersonalAsync(CancellationToken ct)
    {
        if (!Live.DatabaseExists(PlatformMigrationLayout.SystemDb) || !Live.DatabaseExists(PlatformMigrationLayout.AuthDb))
        {
            return new MigrationFailed(PersonalStep, "The split platform stores must both exist.");
        }

        var (layout, layoutCheck) = await InspectLayoutAsync(InspectStores.Where(Live.DatabaseExists).ToArray(), ct);
        if (layout != InspectLayout.Split || !layoutCheck.Passed)
        {
            return new MigrationFailed(PersonalStep, "A verified split layout is required.");
        }

        var checks = new List<MigrationCheck> { layoutCheck };
        var residency = new TieredStorageStore(Live);
        var users = new DocumentCursor(Live, PlatformMigrationLayout.AuthDb, PlatformMigrationLayout.UsersCollection, _options.BatchSize);
        var region = Environment.GetEnvironmentVariable("TS_REGION") is { Length: > 0 } r ? r : "local";
        var expected = new HashSet<string>(StringComparer.Ordinal);
        var count = 0;
        while (true)
        {
            var (user, failure) = Unpack(await users.NextAsync(ct));
            if (failure is not null)
            {
                return new MigrationFailed(PersonalStep, "Could not read the console user directory.");
            }
            if (user is null)
            {
                break;
            }

            var tenantId = PersonalTenantId(user.Id);
            var databaseId = TenantIdentity.DatabaseId(PlatformIdentity.ProjectId, tenantId, PersonalSpec);
            var check = $"personal:{Count(++count)}";
            if (!expected.Add(databaseId) || !await PersonalBindingAsync(user.Id, tenantId, ct))
            {
                checks.Add(Fail(check, "Invalid, missing or duplicate personal database binding."));
                continue;
            }

            var handle = PersonalHandle(tenantId);
            var key = SystemStore.ResolveEngineKey(PlatformIdentity.ProjectId, handle);
            var record = await ReadPersonalRecordAsync(PlatformMigrationLayout.DatabasesCollection, databaseId, ct);
            if (record is null)
            {
                checks.Add(Fail(check, "The database reservation is missing."));
                continue;
            }
            var db = SystemStore.ToDatabaseInfo(record);
            var valid = TenantAccess.Verify(PlatformIdentity.ProjectId, db) switch
            {
                VerifiedTenantBinding => true,
                OrdinaryDatabaseBinding or TenantBindingMismatch => false,
            };
            if (!valid || db.Name != handle || !IsPersonalReservation(db, tenantId))
            {
                checks.Add(Fail(check, "The database reservation is inconsistent."));
                continue;
            }
            if (db.Regions.Count > 0 && !db.Regions.Contains(region, StringComparer.Ordinal))
            {
                checks.Add(Pass(check, "outside this region"));
                continue;
            }
            checks.Add(await ProbePersonalAsync(residency, check, key, ct));
        }

        var directory = await CheckPersonalDirectoryAsync(expected, ct);
        checks.Add(directory);
        var report = new MigrationReport(PersonalStep, InspectRunId, MigrationPhase.Planned, checks, [], []);
        return report.Passed ? report : new MigrationRefused(report, "Personal database verification incomplete.");
    }

    private async ValueTask<StoredDocument?> ReadPersonalRecordAsync(string collection, string id, CancellationToken ct) =>
        await Live.GetDocumentAsync(PlatformMigrationLayout.SystemDb, collection, id, cancellationToken: ct) switch
        {
            StoredDocument doc => doc,
            DocumentNotFound or CollectionNotFound or EngineValidationFailure or StorageFailure => null,
        };

    private async ValueTask<bool> PersonalBindingAsync(string userId, string tenantId, CancellationToken ct)
    {
        var tenant = await ReadPersonalRecordAsync(SystemStore.TenantsCol, tenantId, ct);
        return tenant is not null && ReadString(tenant, "project_id") == PlatformIdentity.ProjectId
            && ReadString(tenant, "type") == PersonTenantType
            && ReadString(tenant, "external_id") == TenantIdentity.PersonalExternalId(ConsoleAppId, userId);
    }

    private async ValueTask<MigrationCheck> CheckPersonalDirectoryAsync(HashSet<string> expected, CancellationToken ct)
    {
        const string check = "platform_directory";
        var shared = 0;
        var extra = 0;
        var projects = 0;
        var expectedHandles = InspectHandles.Length - (Live.DatabaseExists(SystemStore.DashboardDb) ? 0 : 1);
        var personal = 0;
        string? cursor = null;
        do
        {
            var filter = new FilterNode(FilterOperator.Eq, "project_id",
                JsonSerializer.SerializeToElement(PlatformIdentity.ProjectId, ServerJson.Options));
            var request = new QueryRequest(Where: filter, Sort: [new SortSpec("id")],
                Limit: _options.BatchSize, IncludeTotal: false, Cursor: cursor);
            var page = await Live.QueryAsync(SystemStore.SystemDb, PlatformMigrationLayout.DatabasesCollection, request, ct) switch
            {
                QueryResponse response => response,
                CollectionNotFound or EngineValidationFailure or StorageFailure => null,
            };
            if (page is null)
            {
                return Fail(check, "Could not read the platform database directory.");
            }
            foreach (var row in page.Items)
            {
                if (expected.Remove(row.Id))
                {
                    personal++;
                }
                else if (InspectHandles.Any(h => h.Id == row.Id && h.Name == ReadString(row, "name")))
                {
                    shared++;
                }
                else if (ReadString(row, "tenant_name") == "views" && ReadString(row, "tenant_service") == "dashboard")
                {
                    projects++;
                }
                else
                {
                    extra++;
                }
            }
            cursor = page.NextCursor;
        }
        while (cursor is not null);
        var detail = $"{Count(personal)} personal, {Count(shared)} shared, {Count(projects)} project dashboards, {Count(extra)} other, {Count(expected.Count)} missing";
        return personal > 0 && expected.Count == 0 && shared == expectedHandles ? Pass(check, detail) : Fail(check, detail);
    }

    private async ValueTask<MigrationCheck> ProbePersonalAsync(TieredStorageStore residency, string check, string key, CancellationToken ct)
    {
        var local = Live.DatabaseExists(key);
        DatabaseStorageState? cold = null;
        if (!local)
        {
            var state = await residency.GetAsync(key, ct);
            var (known, snapshot) = state switch
            {
                TierStateMissing => (true, (DatabaseStorageState?)null),
                DatabaseStorageState { Tier: StorageTier.Cold } storage => (true, storage),
                DatabaseStorageState or TierStorageFailure => (false, null),
            };
            cold = snapshot;
            if (!known)
            {
                return Fail(check, "Cannot establish database residency.");
            }
        }

        var exists = local || cold is not null;
        var root = Directory.CreateTempSubdirectory("ts-personal-");
        try
        {
            var path = Path.Combine(root.CreateSubdirectory("dbs").FullName, key + ".db");
            if (cold is not null)
            {
                if (await RestoreColdCopyAsync(key, cold, path, ct) is { } failure)
                {
                    return Fail(check, failure);
                }
            }
            else if (local)
            {
                var exported = await Live.ExportSnapshotAsync(key, path, durable: false, ct) switch
                {
                    SnapshotExported => true,
                    SnapshotNotFound or StorageFailure => false,
                };
                if (!exported)
                {
                    return Fail(check, "Could not capture a local snapshot.");
                }
            }

            await using var probe = new DocumentEngine(root.FullName, _time, _options.Node);
            if (exists && (!probe.DatabaseExists(key) || !await IntegrityOkAsync(probe, key, ct)))
            {
                return Fail(check, "Snapshot integrity check failed.");
            }
            var (collections, error) = exists ? Split(await ListCollectionsAsync(probe, key, ct)) : (Array.Empty<CollectionDefinition>(), null);
            if (error is not null)
            {
                return Fail(check, "Cannot read the local schema.");
            }
            var initialized = collections.Count != 0;
            var project = Guid.NewGuid().ToString("N");
            foreach (var schema in Personal)
            {
                if (!initialized && !await CreateSchemaAsync(probe, key, schema, ct))
                {
                    return Fail(check, "Schema creation failed in isolated storage.");
                }
                if (!await RoundTripPreferenceAsync(probe, key, schema.Name, project, ct))
                {
                    return Fail(check, $"Read/write check failed for {schema.Name} in isolated storage.");
                }
            }
            var result = initialized ? "snapshot verified" : exists ? "empty file verified" : "unused reservation verified";
            return Pass(check, cold is null ? result : "cold " + result);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private async ValueTask<string?> RestoreColdCopyAsync(string key, DatabaseStorageState state, string path, CancellationToken ct)
    {
        using var objects = new Storage.ObjectStoreClient(Storage.StorageConfig.FromEnvironment(), _time);
        if (!objects.IsEnabled)
        {
            return "Object storage is unavailable.";
        }
        var node = _options.Node;
        var manifestKey = state.Legacy ? TieredStorageService.LegacyManifestKey(key) : TieredStorageService.ManifestKey(node, key);
        var manifest = await objects.GetBytesAsync(manifestKey, TieredStorageService.MaxManifestBytes, skipSidecar: true, ct) switch
        {
            Storage.ObjectBytes bytes => TieredStorageService.ParseManifest(key, bytes.Content),
            Storage.ObjectNotFound or Storage.StorageError => null,
        };
        if (manifest is null)
        {
            return "Cold manifest missing or unreadable.";
        }

        var snapshot = manifest.SnapshotKey ?? TieredStorageService.LegacySnapshotKey(key);
        if (state.Legacy ? snapshot != TieredStorageService.LegacySnapshotKey(key)
            : !snapshot.StartsWith(TieredStorageService.NodePrefix(node, key), StringComparison.Ordinal)
                || snapshot != state.S3Key || !string.Equals(state.RawSha256, manifest.RawSha256, StringComparison.OrdinalIgnoreCase)
                || state.RestoreEpoch != manifest.RestoreEpoch || state.LastSeq != manifest.LastSeq || state.MaxHlc != manifest.Hlc)
        {
            return "Cold manifest does not match the recorded snapshot.";
        }

        using var backups = new BackupStore(Live);
        var current = await backups.GetAuthoritativeEpochAsync(key, ct) switch
        {
            long epoch => epoch <= manifest.RestoreEpoch,
            BackupStorageFailure => false,
        };
        var active = await Live.GetDatabaseTombstoneAsync(key, ct) switch
        {
            DatabaseTombstone found => found.Hlc < manifest.Hlc,
            DatabaseTombstoneMissing => true,
            StorageFailure => false,
        };
        if (!current || !active)
        {
            return "Snapshot is stale or its status cannot be confirmed.";
        }

        var codec = new Storage.SnapshotStreamCodec(_time);
        var download = await codec.DownloadAndDecompressAsync(objects, snapshot, path, manifest.RawSha256, manifest.CompressedSha256,
            manifest.RawBytes, manifest.CompressedBytes, durable: false, ct);
        return download switch
        {
            Storage.DecompressedSnapshotInfo info when info.RawBytes == manifest.RawBytes && info.CompressedBytes == manifest.CompressedBytes => null,
            Storage.DecompressedSnapshotInfo or Storage.SnapshotCorrupt => "Cold snapshot failed integrity or size checks.",
            Storage.SnapshotNotFound or Storage.StorageError => "Cold snapshot unavailable.",
        };
    }

    private static async ValueTask<bool> IntegrityOkAsync(DocumentEngine probe, string key, CancellationToken ct) =>
        await probe.CheckIntegrityAsync(key, ct) switch
        {
            DatabaseIntegrityOk => true,
            DatabaseIntegrityMissing or DatabaseIntegrityCorrupt or StorageFailure => false,
        };

    private static async ValueTask<bool> CreateSchemaAsync(DocumentEngine probe, string key, CreateCollectionRequest schema, CancellationToken ct) =>
        await probe.CreateCollectionAsync(key, schema, ct) switch
        {
            CollectionDefinition => true,
            CollectionAlreadyExists or EngineValidationFailure or StorageFailure => false,
        };

    private async ValueTask<bool> RoundTripPreferenceAsync(DocumentEngine probe, string key, string collection, string project, CancellationToken ct)
    {
        var data = new Dictionary<string, object?> { [ProjectField] = project };
        if (collection == PinsCollection || collection == RecentsCollection)
        {
            data[DatabaseField] = "sample";
            data[collection == PinsCollection ? PinnedAtField : SelectedAtField] = _time.GetUtcNow();
        }
        var payload = JsonSerializer.SerializeToElement(data, ServerJson.Options);
        var inserted = await probe.InsertDocumentAsync(key, collection, payload, cancellationToken: ct) switch
        {
            StoredDocument document => document,
            CollectionNotFound or DocumentNotFound or EngineValidationFailure or UniqueConstraintFailure or ForeignKeyFailure or StorageFailure => null,
        };
        if (inserted is null)
        {
            return false;
        }

        return await probe.GetDocumentAsync(key, collection, inserted.Id, cancellationToken: ct) switch
        {
            StoredDocument read => ReadString(read, ProjectField) == project,
            CollectionNotFound or DocumentNotFound or EngineValidationFailure or StorageFailure => false,
        };
    }
}
