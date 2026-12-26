using Microsoft.Data.Sqlite;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine.Replication;

internal static partial class OpLogApplier
{
    private const string LatestDescriptionSql = $"""
        SELECT hlc, origin_node FROM _ts_oplog
        WHERE collection = @collection AND kind = '{OpLogKinds.CollectionDescriptionSet}' AND superseded = 0
          AND kind NOT IN ('doc_insert', 'doc_update', 'doc_upsert', 'doc_delete')
          AND COALESCE(epoch_hlc, 0) = @epochHlc AND COALESCE(epoch_origin, '') = @epochOrigin
        ORDER BY hlc DESC, origin_node DESC LIMIT 1;
        """;

    private static async ValueTask<ApplyRemoteOpOutcome> StageDescriptionAsync(
        SqliteConnection conn, SqliteTransaction tx, Dictionary<string, CollectionDefinition> schemas,
        OpLogEntry entry, CollectionHistory history, CollectionDescriptionPayload payload, string now, CancellationToken cancellationToken)
    {
        if (payload.Collection != entry.Collection)
        {
            return Invalid(entry, "Payload collection does not match op collection.");
        }
        var description = CollectionDescription.Normalize(payload.Description);
        if (CollectionDescription.Validate(description) is { } error)
        {
            return Invalid(entry, error);
        }
        if (!schemas.TryGetValue(entry.Collection, out var schema))
        {
            return await StageMissingCollectionAsync(conn, tx, entry, history, now, cancellationToken).ConfigureAwait(false);
        }
        if (await IncarnationGateAsync(conn, tx, entry, history, now, cancellationToken).ConfigureAwait(false) is { } stale)
        {
            return stale;
        }

        var versions = await SqliteAdapter.QueryAsync(conn, tx, LatestDescriptionSql,
            [
                ("@collection", entry.Collection),
                ("@epochHlc", entry.Epoch?.Hlc ?? 0L),
                ("@epochOrigin", entry.Epoch?.OriginNode ?? string.Empty),
            ],
            static reader => new DocVersionRecord(reader.GetInt64(0), reader.GetString(1)),
            cancellationToken).ConfigureAwait(false);
        return versions switch
        {
            SqliteBusy busy => StorageFailure.Busy(busy.Detail),
            SqliteStorageFailure failure => new StorageFailure(failure.Detail),
            IReadOnlyList<DocVersionRecord> rows when rows is [var latest] && !IncomingWins(entry, latest) =>
                await RecordSupersededAsync(conn, tx, entry, latest.Hlc, latest.OriginNode, now, cancellationToken).ConfigureAwait(false),
            IReadOnlyList<DocVersionRecord> => await CompleteSchemaAsync(
                entry,
                await DocumentEngine.ApplyCollectionMetadataAsync(conn, tx, schema with { Description = description }, now, cancellationToken).ConfigureAwait(false),
                () => RecordAppliedAsync(conn, tx, entry, now, cancellationToken)).ConfigureAwait(false),
        };
    }
}
