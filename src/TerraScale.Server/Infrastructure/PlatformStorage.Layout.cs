using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Server.Features.Tiering;

namespace TerraScale.Server.Infrastructure;

public static partial class PlatformStorage
{
    private const string LayoutField = PlatformMigrationLayout.LayoutField;
    private const string SourceField = PlatformMigrationLayout.SourceField;
    private const string RecordedAtField = PlatformMigrationLayout.RecordedAtField;

    private readonly record struct MarkerFound(string Source);

    private readonly record struct MarkerAbsent;

    private readonly union MarkerRead(MarkerFound, MarkerAbsent, SystemStorageError);

    private readonly record struct DatabasePresent;

    private readonly record struct DatabaseAbsentLocally;

    private readonly union DatabaseState(DatabasePresent, DatabaseAbsentLocally, SystemStorageError);

    private readonly union RowCount(long, SystemStorageError);

    private readonly union CrossRefScan(IReadOnlyList<string>, SystemStorageError);

    public static async ValueTask<PlatformLayoutOutcome> ResolveAsync(
        DocumentEngine engine,
        ServerConfig config,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(timeProvider);
        var fenceRefusal = PlatformMigrationFence.Read(config.DataDirectory) switch
        {
            PlatformMigrationFenceRecord fence => PlatformMigrationFence.RefusalReason(fence),
            PlatformFenceAbsent => null,
            PlatformFenceUnreadable unreadable => unreadable.Detail,
        };
        if (fenceRefusal is not null)
        {
            return new PlatformLayoutRefused(fenceRefusal);
        }

        var resolved = config.PlatformSplit
            ? await ResolveSplitAsync(engine, timeProvider, cancellationToken)
            : await ResolveLegacyAsync(engine, cancellationToken);
        return Commit(resolved);
    }

    public static async ValueTask<PlatformLayoutRecordOutcome> RecordMigratedLayoutAsync(
        DocumentEngine engine,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(timeProvider);
        var auth = await LocalDatabaseStateAsync(engine, AuthDbKey, cancellationToken);
        return auth switch
        {
            DatabasePresent => await RecordMarkersAsync(engine, MigrationSource, timeProvider, cancellationToken),
            DatabaseAbsentLocally => new PlatformLayoutRefused("The auth database must be populated before the split layout can be recorded."),
            SystemStorageError s => s,
        };
    }

    public static async ValueTask<CrossStoreRefOutcome> FindCrossStoreRefsAsync(DocumentEngine engine, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(engine);
        var scanned = await ScanCrossStoreRefsAsync(engine, cancellationToken);
        return scanned switch
        {
            IReadOnlyList<string> refs => new CrossStoreRefs(refs),
            SystemStorageError s => s,
        };
    }

    private static async ValueTask<PlatformLayoutOutcome> ResolveLegacyAsync(DocumentEngine engine, CancellationToken cancellationToken)
    {
        var marker = await ReadMarkerAsync(engine, SystemDb, cancellationToken);
        return marker switch
        {
            MarkerFound => new PlatformLayoutRefused(
                $"This installation uses the split platform layout; set {ServerConfig.PlatformSplitVariable}=true to start it."),
            MarkerAbsent => new PlatformLegacyLayout(),
            SystemStorageError s => s,
        };
    }

    private static async ValueTask<PlatformLayoutOutcome> ResolveSplitAsync(DocumentEngine engine, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        var marker = await ReadMarkerAsync(engine, SystemDb, cancellationToken);
        return marker switch
        {
            MarkerFound found => await ConfirmRecordedSplitAsync(engine, found.Source, cancellationToken),
            MarkerAbsent => await ProvisionFreshSplitAsync(engine, timeProvider, cancellationToken),
            SystemStorageError s => s,
        };
    }

    private static async ValueTask<PlatformLayoutOutcome> ConfirmRecordedSplitAsync(DocumentEngine engine, string source, CancellationToken cancellationToken)
    {
        var auth = await LocalDatabaseStateAsync(engine, AuthDbKey, cancellationToken);
        return auth switch
        {
            DatabasePresent => await ConfirmAuthMarkerAsync(engine, source, cancellationToken),
            DatabaseAbsentLocally => new PlatformLayoutRefused("The split platform layout is recorded but the auth database is missing; restore it before starting."),
            SystemStorageError s => s,
        };
    }

    private static async ValueTask<PlatformLayoutOutcome> ConfirmAuthMarkerAsync(DocumentEngine engine, string source, CancellationToken cancellationToken)
    {
        var authMarker = await ReadMarkerAsync(engine, AuthDbKey, cancellationToken);
        return authMarker switch
        {
            MarkerFound marker when !string.Equals(source, marker.Source, StringComparison.Ordinal) =>
                new PlatformLayoutRefused("The system and auth layout records do not match."),
            MarkerFound when string.Equals(source, FreshSource, StringComparison.Ordinal) => await WhenEmptyAsync(
                engine,
                SystemDb,
                "users",
                "Accounts appeared in the system database of a fresh split installation; it needs a recorded migration.",
                () => RefuseCrossStoreRefsAsync(engine, new PlatformSplitLayout(source), cancellationToken),
                cancellationToken),
            MarkerFound => await RefuseCrossStoreRefsAsync(engine, new PlatformSplitLayout(source), cancellationToken),
            MarkerAbsent => new PlatformLayoutRefused("The auth database has no split layout record; restore the matching auth database before starting."),
            SystemStorageError s => s,
        };
    }

    private static ValueTask<PlatformLayoutOutcome> ProvisionFreshSplitAsync(DocumentEngine engine, TimeProvider timeProvider, CancellationToken cancellationToken) =>
        WhenEmptyAsync(
            engine,
            SystemDb,
            "users",
            PopulatedReason("users"),
            () => WhenEmptyAsync(
                engine,
                SystemDb,
                "projects",
                PopulatedReason("projects"),
                () => ProvisionUnclaimedAuthAsync(engine, timeProvider, cancellationToken),
                cancellationToken),
            cancellationToken);

    private static string PopulatedReason(string collection) =>
        $"{ServerConfig.PlatformSplitVariable}=true needs a fresh installation or a completed migration; this system database already holds {collection}.";

    private static async ValueTask<PlatformLayoutOutcome> ProvisionUnclaimedAuthAsync(DocumentEngine engine, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        var auth = await LocalDatabaseStateAsync(engine, AuthDbKey, cancellationToken);
        return auth switch
        {
            DatabasePresent => await WhenEmptyAsync(
                engine,
                AuthDbKey,
                "users",
                "The auth database holds accounts but the system database has no split layout record.",
                () => RecordFreshAsync(engine, timeProvider, cancellationToken),
                cancellationToken),
            DatabaseAbsentLocally => await RecordFreshAsync(engine, timeProvider, cancellationToken),
            SystemStorageError s => s,
        };
    }

    private static async ValueTask<PlatformLayoutOutcome> RecordFreshAsync(DocumentEngine engine, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        var recorded = await RecordMarkersAsync(engine, FreshSource, timeProvider, cancellationToken);
        return recorded switch
        {
            PlatformLayoutRecorded done => await RefuseCrossStoreRefsAsync(engine, new PlatformSplitLayout(done.Source), cancellationToken),
            PlatformLayoutRefused refused => refused,
            SystemStorageError s => s,
        };
    }

    private static async ValueTask<PlatformLayoutOutcome> WhenEmptyAsync(
        DocumentEngine engine,
        string databaseKey,
        string collection,
        string refusal,
        Func<ValueTask<PlatformLayoutOutcome>> next,
        CancellationToken cancellationToken)
    {
        var counted = await CountAsync(engine, databaseKey, collection, cancellationToken);
        return counted switch
        {
            long rows when rows > 0 => new PlatformLayoutRefused(refusal),
            long => await next(),
            SystemStorageError s => s,
        };
    }

    private static async ValueTask<PlatformLayoutOutcome> RefuseCrossStoreRefsAsync(DocumentEngine engine, PlatformSplitLayout split, CancellationToken cancellationToken)
    {
        var scanned = await ScanCrossStoreRefsAsync(engine, cancellationToken);
        return scanned switch
        {
            IReadOnlyList<string> { Count: 0 } => split,
            IReadOnlyList<string> refs => new PlatformLayoutRefused(
                $"System collections still reference auth collections and need migration: {string.Join(", ", refs)}."),
            SystemStorageError s => s,
        };
    }

    private static async ValueTask<CrossRefScan> ScanCrossStoreRefsAsync(DocumentEngine engine, CancellationToken cancellationToken)
    {
        var listed = await engine.ListCollectionsAsync(SystemDb, cancellationToken);
        return listed switch
        {
            IReadOnlyList<CollectionDefinition> collections => (IReadOnlyList<string>)collections
                .Where(static collection => !AuthCollections.Contains(collection.Name))
                .SelectMany(static collection => collection.Fields
                    .Where(static field => field is { Type: FieldType.Ref, RefCollection: { } target } && AuthCollections.Contains(target))
                    .Select(field => $"{collection.Name}.{field.Name}"))
                .ToArray(),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private static async ValueTask<PlatformLayoutRecordOutcome> RecordMarkersAsync(
        DocumentEngine engine,
        string source,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        foreach (var databaseKey in (string[])[AuthDbKey, DashboardDbKey])
        {
            var created = await engine.CreateEmptyDatabaseAsync(databaseKey, cancellationToken);
            var failure = created switch
            {
                DbCreatedEmpty => (SystemStorageError?)null,
                DbAlreadyLocal => null,
                StorageFailure s => new SystemStorageError(s.Detail),
            };
            if (failure is { } failed)
            {
                return failed;
            }
        }

        foreach (var databaseKey in (string[])[AuthDbKey, SystemDb])
        {
            if (await WriteMarkerAsync(engine, databaseKey, source, timeProvider, cancellationToken) is { } failure)
            {
                return failure;
            }
        }

        return new PlatformLayoutRecorded(source);
    }

    private static async ValueTask<SystemStorageError?> WriteMarkerAsync(
        DocumentEngine engine,
        string databaseKey,
        string source,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var created = await engine.CreateCollectionAsync(databaseKey, LayoutDefinition(), cancellationToken);
        var schemaFailure = created switch
        {
            CollectionDefinition => (SystemStorageError?)null,
            CollectionAlreadyExists => null,
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
        if (schemaFailure is { } failed)
        {
            return failed;
        }

        var payload = SystemDocuments.BuildJson(new Dictionary<string, object?>
        {
            [LayoutField] = SplitLayoutName,
            [SourceField] = source,
            [RecordedAtField] = SystemDocuments.Timestamp(timeProvider.GetUtcNow()),
        });
        var id = source == FreshSource ? PlatformMigrationLayout.FreshLayoutDocumentId : LayoutDocumentId;
        var written = await engine.UpsertDocumentAsync(databaseKey, LayoutCollection, id, payload, cancellationToken);
        return written switch
        {
            StoredDocument => null,
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            DocumentNotFound dnf => new SystemStorageError(dnf.Id),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private static CreateCollectionRequest LayoutDefinition() =>
        new(
            LayoutCollection,
            CollectionMode.Schema,
            [
                new FieldDefinition(LayoutField, FieldType.Text, Required: true),
                new FieldDefinition(SourceField, FieldType.Text, Required: true),
                new FieldDefinition(RecordedAtField, FieldType.DateTime, Required: true),
            ]);

    private static async ValueTask<MarkerRead> ReadMarkerAsync(DocumentEngine engine, string databaseKey, CancellationToken cancellationToken)
    {
        var found = await PlatformMigrationLayout.ReadLayoutAsync(engine, databaseKey, cancellationToken);
        return found switch
        {
            StoredDocument doc when string.Equals(SystemDocuments.ReadString(doc, LayoutField), SplitLayoutName, StringComparison.Ordinal)
                && SystemDocuments.ReadString(doc, SourceField) is { } source && source is FreshSource or MigrationSource
                => new MarkerFound(source),
            StoredDocument => new SystemStorageError($"The platform layout record in '{databaseKey}' is not recognized."),
            CollectionNotFound => new MarkerAbsent(),
            DocumentNotFound => new MarkerAbsent(),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private static async ValueTask<DatabaseState> LocalDatabaseStateAsync(DocumentEngine engine, string databaseKey, CancellationToken cancellationToken)
    {
        var checkedDb = await engine.CheckIntegrityAsync(databaseKey, cancellationToken);
        return checkedDb switch
        {
            DatabaseIntegrityOk => new DatabasePresent(),
            DatabaseIntegrityMissing => new DatabaseAbsentLocally(),
            DatabaseIntegrityCorrupt corrupt => new SystemStorageError($"Database '{databaseKey}' failed its integrity check: {corrupt.Detail}"),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private static async ValueTask<RowCount> CountAsync(DocumentEngine engine, string databaseKey, string collection, CancellationToken cancellationToken)
    {
        var counted = await engine.CountDocumentsAsync(databaseKey, collection, cancellationToken: cancellationToken);
        return counted switch
        {
            long total => total,
            CollectionNotFound => 0L,
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }
}

public readonly record struct CrossStoreRefs(IReadOnlyList<string> Fields);

public readonly union CrossStoreRefOutcome(CrossStoreRefs, SystemStorageError);
