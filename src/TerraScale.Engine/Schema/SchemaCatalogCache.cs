using TerraScale.Engine.Storage;

namespace TerraScale.Engine.Schema;

internal sealed record CatalogSnapshot(
    string Token,
    Dictionary<string, CollectionDefinition> Schemas,
    Dictionary<string, CollectionStorageMetadata>? Storage = null);

internal readonly record struct CatalogRow(long Kind, string? Name, string Value);

internal readonly record struct CatalogSource(DbLeaseSlot? Slot, int SchemaVersion)
{
    public static CatalogSource Of(DbLeaseSlot? slot) => new(slot, slot?.SchemaVersion ?? 0);

    public CompiledSchemaCatalog? Current => Slot?.Catalog is { } catalog && Slot.SchemaVersion == SchemaVersion ? catalog : null;
}

internal static class SchemaCatalogCache
{
    private const string NewTokenSql = "UPDATE _ts_catalog_version SET token = lower(hex(randomblob(16))) WHERE id = 1;";

    public const string BootstrapSql = $"""
        CREATE TABLE IF NOT EXISTS _ts_catalog_version (
            id INTEGER PRIMARY KEY CHECK (id = 1),
            token TEXT NOT NULL
        );
        INSERT OR IGNORE INTO _ts_catalog_version (id, token) VALUES (1, lower(hex(randomblob(16))));
        CREATE TRIGGER IF NOT EXISTS _ts_catalog_version_insert AFTER INSERT ON _ts_collections BEGIN {NewTokenSql} END;
        CREATE TRIGGER IF NOT EXISTS _ts_catalog_version_update AFTER UPDATE OF name, definition ON _ts_collections BEGIN {NewTokenSql} END;
        CREATE TRIGGER IF NOT EXISTS _ts_catalog_version_delete AFTER DELETE ON _ts_collections BEGIN {NewTokenSql} END;
        """;

    public const string TokenSql = "SELECT token FROM _ts_catalog_version WHERE id = 1;";

    public const long TokenRow = 0;

    public const string SnapshotSql = """
        SELECT 0, NULL, token FROM _ts_catalog_version WHERE id = 1
        UNION ALL
        SELECT 1, name, definition FROM _ts_collections
        ORDER BY 1 ASC, 2 ASC;
        """;

    public const string StorageSql = CompiledCollectionStorage.InspectSql;

    private static readonly BoundedLruCache<CatalogSnapshot> Snapshots = new(DocumentEngine.ReadMaxHotDatabases());

    public static Dictionary<string, CollectionDefinition>? TryGet(string databasePath, string token) =>
        Snapshots.TryGet(databasePath, out var snapshot) && string.Equals(snapshot.Token, token, StringComparison.Ordinal)
            ? snapshot.Schemas
            : null;

    public static Dictionary<string, CollectionStorageMetadata>? TryGetStorage(string databasePath, string token) =>
        Snapshots.TryGet(databasePath, out var snapshot) && string.Equals(snapshot.Token, token, StringComparison.Ordinal)
            ? snapshot.Storage
            : null;

    public static void Store(string databasePath, CatalogSnapshot snapshot) => Snapshots.Set(databasePath, snapshot);

    public static void StoreStorage(string databasePath, string token, Dictionary<string, CollectionStorageMetadata> storage)
    {
        if (Snapshots.TryGet(databasePath, out var snapshot) && string.Equals(snapshot.Token, token, StringComparison.Ordinal))
        {
            Snapshots.Set(databasePath, snapshot with { Storage = storage });
        }
    }

    internal static void Evict(string databaseKey) => _ = Snapshots.Remove(databaseKey);
}
