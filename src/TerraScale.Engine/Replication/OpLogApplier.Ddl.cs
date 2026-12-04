using Microsoft.Data.Sqlite;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine.Replication;

internal static partial class OpLogApplier
{
    private static async ValueTask<ApplyRemoteOpOutcome?> DroppedAfterAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        OpLogEntry entry,
        string now,
        CancellationToken cancellationToken)
    {
        var drop = await FindLatestDropAsync(conn, tx, entry.Collection, cancellationToken).ConfigureAwait(false);
        return drop switch
        {
            CollectionDropRecord dropped when !IncomingWins(entry, new DocVersionRecord(dropped.Hlc, dropped.OriginNode)) =>
                await RecordSupersededAsync(conn, tx, entry, dropped.Hlc, dropped.OriginNode, now, cancellationToken).ConfigureAwait(false),
            CollectionDropRecord => null,
            CollectionNeverDropped => null,
            StorageFailure f => f,
        };
    }

    private static async ValueTask<ApplyRemoteOpOutcome?> RecreatedAfterAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        OpLogEntry entry,
        string now,
        CancellationToken cancellationToken)
    {
        var version = await ReadCollectionVersionAsync(conn, tx, entry.Collection, cancellationToken).ConfigureAwait(false);
        return version switch
        {
            DocVersionRecord created when created.Hlc > 0 && !IncomingWins(entry, created) =>
                await RecordSupersededAsync(conn, tx, entry, created.Hlc, created.OriginNode, now, cancellationToken).ConfigureAwait(false),
            DocVersionRecord => null,
            DocVersionMissing => null,
            StorageFailure f => f,
        };
    }

    private static async ValueTask<ApplyRemoteOpOutcome> ResolveExistingCollectionAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        OpLogEntry entry,
        string now,
        CancellationToken cancellationToken)
    {
        var version = await ReadCollectionVersionAsync(conn, tx, entry.Collection, cancellationToken).ConfigureAwait(false);
        return version switch
        {
            DocVersionRecord current when current.Hlc > 0 && !IncomingWins(entry, current) =>
                await RecordSupersededAsync(conn, tx, entry, current.Hlc, current.OriginNode, now, cancellationToken).ConfigureAwait(false),
            DocVersionRecord => await StampCollectionVersionAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false),
            DocVersionMissing => await RecordAppliedAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false),
            StorageFailure f => f,
        };
    }

    private static async ValueTask<ApplyRemoteOpOutcome> StampCollectionVersionAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        OpLogEntry entry,
        string now,
        CancellationToken cancellationToken)
    {
        var stamped = await SqliteAdapter.ExecuteAsync(
            conn,
            tx,
            "UPDATE _ts_collections SET hlc = @hlc, origin_node = @origin WHERE name = @name;",
            [("@hlc", entry.Hlc), ("@origin", entry.OriginNode), ("@name", entry.Collection)],
            cancellationToken).ConfigureAwait(false);
        return await CompleteAsync(entry, stamped, () => RecordAppliedAsync(conn, tx, entry, now, cancellationToken)).ConfigureAwait(false);
    }

    private static async ValueTask<DocVersionLookupOutcome> ReadCollectionVersionAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string collection,
        CancellationToken cancellationToken)
    {
        var rows = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            "SELECT hlc, origin_node FROM _ts_collections WHERE name = @name LIMIT 1;",
            [("@name", collection)],
            static reader => new DocVersionRecord(reader.GetInt64(0), reader.GetString(1)),
            cancellationToken).ConfigureAwait(false);
        return rows switch
        {
            IReadOnlyList<DocVersionRecord> found when found.Count > 0 => found[0],
            IReadOnlyList<DocVersionRecord> => new DocVersionMissing(),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<ApplyRemoteOpOutcome> StageDropFieldAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        OpLogEntry entry,
        CollectionDropFieldPayload payload,
        string now,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(payload.Collection, entry.Collection, StringComparison.Ordinal))
        {
            return Invalid(entry, "Payload collection does not match op collection.");
        }
        if (!schemas.TryGetValue(entry.Collection, out var schema))
        {
            return await StageMissingCollectionAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false);
        }
        if (await DroppedAfterAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false) is { } staleIncarnation)
        {
            return staleIncarnation;
        }
        if (!schema.Fields.Any(f => string.Equals(f.Name, payload.FieldName, StringComparison.Ordinal)))
        {
            return await RecordAppliedAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false);
        }

        var validated = DocumentEngine.ValidateDropField(schemas, schema, payload.FieldName);
        return validated switch
        {
            SchemaValidationError err => Invalid(entry, err.Message),
            CollectionDefinition updated => await CompleteSchemaAsync(
                entry,
                await DocumentEngine.ApplyDropFieldDdlAsync(conn, tx, schema, updated, payload.FieldName, now, cancellationToken).ConfigureAwait(false),
                () => RecordAppliedAsync(conn, tx, entry, now, cancellationToken)).ConfigureAwait(false),
        };
    }

    private static async ValueTask<ApplyRemoteOpOutcome> StageDropRelationAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        OpLogEntry entry,
        CollectionDropRelationPayload payload,
        string now,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(payload.Collection, entry.Collection, StringComparison.Ordinal))
        {
            return Invalid(entry, "Payload collection does not match op collection.");
        }
        if (!schemas.TryGetValue(entry.Collection, out var schema))
        {
            return await StageMissingCollectionAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false);
        }
        if (await DroppedAfterAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false) is { } staleIncarnation)
        {
            return staleIncarnation;
        }

        var validated = DocumentEngine.ValidateDropRelation(schema, payload.RelationName);
        return validated switch
        {
            SchemaValidationError => await RecordAppliedAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false),
            CollectionDefinition updated => await CompleteSchemaAsync(
                entry,
                await DocumentEngine.ApplyDropRelationDdlAsync(conn, tx, updated, now, cancellationToken).ConfigureAwait(false),
                () => RecordAppliedAsync(conn, tx, entry, now, cancellationToken)).ConfigureAwait(false),
        };
    }

    private static async ValueTask<CollectionDropLookupOutcome> FindLatestDropAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string collection,
        CancellationToken cancellationToken)
    {
        var rows = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            "SELECT hlc, origin_node FROM _ts_oplog WHERE collection = @collection AND kind = @kind ORDER BY hlc DESC, origin_node DESC LIMIT 1;",
            [("@collection", collection), ("@kind", OpLogKinds.CollectionDrop)],
            static reader => new CollectionDropRecord(reader.GetInt64(0), reader.GetString(1)),
            cancellationToken).ConfigureAwait(false);
        return rows switch
        {
            IReadOnlyList<CollectionDropRecord> found when found.Count > 0 => found[0],
            IReadOnlyList<CollectionDropRecord> => new CollectionNeverDropped(),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }
}
