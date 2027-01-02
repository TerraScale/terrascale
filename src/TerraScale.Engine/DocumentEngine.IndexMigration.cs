using Microsoft.Data.Sqlite;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private readonly record struct ExistingIndex(string Name, bool Unique, string? Sql, string? InlineColumn);

    private const string CollectionIndexesSql = """
        SELECT i.name, i."unique", s.sql,
               CASE WHEN i.origin = 'u' THEN
                   (SELECT min(name) FROM pragma_index_info(i.name) HAVING count(*) = 1)
               END
        FROM pragma_index_list(@table) i
        JOIN sqlite_schema s ON s.type = 'index' AND s.name = i.name AND s.tbl_name = @table;
        """;

    private static async ValueTask<StorageFailure?> MigrateCollectionIndexesAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        if (!SqliteAdapter.TryBeginImmediate(conn, out var transaction, out var refused))
        {
            return refused;
        }

        await using var tx = transaction;
        var loaded = await LoadCatalogSnapshotAsync(conn, tx, cancellationToken).ConfigureAwait(false);
        var failure = loaded switch
        {
            Dictionary<string, CollectionDefinition> schemas => await UpgradeIndexesAsync(conn, tx, schemas.Values, cancellationToken).ConfigureAwait(false),
            StorageFailure error => error,
        };
        if (failure is { } failed)
        {
            return failed;
        }

        var finish = $"{ReplicationSchema.DeferredIndexesSql}\nPRAGMA user_version = {CurrentSchemaVersion};";
        var stamped = await SqliteAdapter.ExecuteAsync(conn, tx, finish, [], cancellationToken).ConfigureAwait(false);
        return MapReplicationWriteFailure(stamped) ?? MapReplicationWriteFailure(await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false));
    }

    private static async ValueTask<StorageFailure?> UpgradeIndexesAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        IEnumerable<CollectionDefinition> schemas,
        CancellationToken cancellationToken)
    {
        foreach (var schema in schemas)
        {
            if (schema.Fields is null || schema.Indexes is null || !Identifiers.IsValidName(schema.Name)
                || schema.Fields.Any(static field => field is null || !Identifiers.IsValidName(field.Name)))
            {
                return new StorageFailure("Invalid collection metadata during index migration.");
            }

            if (schema.Indexes.Count == 0 && !schema.Fields.Any(static field => field.Unique))
            {
                continue;
            }

            var listed = await SqliteAdapter.QueryAsync(
                conn, tx, CollectionIndexesSql, [("@table", Identifiers.CollectionTable(schema.Name))],
                static reader => new ExistingIndex(
                    reader.GetString(0), reader.GetBoolean(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3)),
                cancellationToken).ConfigureAwait(false);
            var failure = listed switch
            {
                IReadOnlyList<ExistingIndex> indexes => await UpgradeCollectionIndexesAsync(conn, tx, schema, indexes, cancellationToken).ConfigureAwait(false),
                SqliteBusy busy => StorageFailure.Busy(busy.Detail),
                SqliteStorageFailure error => new StorageFailure(error.Detail),
            };
            if (failure is { } failed)
            {
                return failed;
            }
        }

        return null;
    }

    private static async ValueTask<StorageFailure?> UpgradeCollectionIndexesAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        IReadOnlyList<ExistingIndex> indexes,
        CancellationToken cancellationToken)
    {
        var owned = indexes.ToDictionary(static index => index.Name, StringComparer.Ordinal);
        var inline = indexes.Select(static index => index.InlineColumn).ToHashSet(StringComparer.Ordinal);
        foreach (var field in schema.Fields)
        {
            if (!field.Unique || inline.Contains(Identifiers.FieldColumn(field.Name)))
            {
                continue;
            }

            var name = Identifiers.UniqueFieldIndexName(schema.Name, field.Name);
            var legacy = $"uq_{schema.Name}_f_{field.Name}";
            if (await UpgradeAsync(name, legacy, SchemaCompiler.BuildUniqueFieldIndexSql(schema.Name, field)).ConfigureAwait(false) is { } failure)
            {
                return failure;
            }
        }

        foreach (var index in schema.Indexes)
        {
            if (SchemaCompiler.ValidateIndexShape(index) is not null || !Identifiers.IsValidName(index.Name))
            {
                return new StorageFailure($"Invalid index metadata on collection '{schema.Name}'.");
            }

            var name = Identifiers.IndexName(schema.Name, index.Name);
            var legacy = $"idx_{schema.Name}_{index.Name}";
            if (SchemaCompiler.IsRedundantDeclaredIndex(schema, index))
            {
                if (owned.ContainsKey(legacy)
                    && MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, tx, DefaultIndexes.DropSql(legacy), [], cancellationToken).ConfigureAwait(false)) is { } dropFailed)
                {
                    return dropFailed;
                }

                continue;
            }

            var failure = SchemaCompiler.BuildCreateIndexSql(schema, index) switch
            {
                DdlSql ddl => await UpgradeAsync(name, legacy, ddl.Sql, index).ConfigureAwait(false),
                SchemaValidationError invalid => new StorageFailure(invalid.Message),
            };
            if (failure is { } failed)
            {
                return failed;
            }
        }

        return null;

        async ValueTask<StorageFailure?> UpgradeAsync(string name, string legacy, string sql, IndexDefinition? declaration = null)
        {
            var present = owned.TryGetValue(legacy, out var previous);
            if (present && previous.Unique && !MatchesUniqueIndex(previous, name, sql, schema, declaration))
            {
                return new StorageFailure($"Index '{legacy}' differs from its declared definition. Review the existing constraint before upgrading.");
            }

            var created = await SqliteAdapter.ExecuteAsync(conn, tx, sql, [], cancellationToken).ConfigureAwait(false);
            if (MapReplicationWriteFailure(created) is { } failure)
            {
                return new StorageFailure($"Cannot migrate index '{name}': {failure.Detail}");
            }

            return !present
                ? null
                : MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, tx, DefaultIndexes.DropSql(legacy), [], cancellationToken).ConfigureAwait(false));
        }
    }

    private static bool MatchesUniqueIndex(ExistingIndex index, string name, string sql, CollectionDefinition schema, IndexDefinition? declaration)
    {
        if (index.Sql is not { } stored)
        {
            return false;
        }

        var renamed = stored.Replace(Identifiers.Quote(index.Name), Identifiers.Quote(name), StringComparison.Ordinal);
        if (DefaultIndexes.SameIndexText(renamed, sql))
        {
            return true;
        }

        if (declaration is not null
            && SchemaCompiler.BuildCreateIndexSql(schema, declaration, compact: true) is DdlSql compactCurrent
            && DefaultIndexes.SameIndexText(renamed, compactCurrent.Sql))
        {
            return true;
        }

        if (declaration is not { Unique: true } || !DefaultIndexes.ReadsPromotedFieldFromExtra(schema, stored, sql))
        {
            return false;
        }

        var roots = DefaultIndexes.ExtraRoots(stored);
        var original = schema with { Fields = schema.Fields.Where(field => !roots.Contains(field.Name)).ToArray() };
        var matchesLegacy = SchemaCompiler.BuildCreateIndexSql(original, declaration, compact: false) switch
        {
            DdlSql ddl => DefaultIndexes.SameIndexText(renamed, ddl.Sql),
            SchemaValidationError => false,
        };
        if (matchesLegacy)
        {
            return true;
        }

        return SchemaCompiler.BuildCreateIndexSql(original, declaration, compact: true) switch
        {
            DdlSql ddl => DefaultIndexes.SameIndexText(renamed, ddl.Sql),
            SchemaValidationError => false,
        };
    }
}
