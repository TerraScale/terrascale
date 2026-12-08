using Microsoft.Data.Sqlite;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine.Replication;

internal static partial class OpLogApplier
{
    private static readonly string IncomingDominatedSql = $"""
        SELECT {ReplicationSchema.CompactionDominatedSql}
        FROM (SELECT @collection AS collection, @docId AS doc_id, @hlc AS hlc, @origin AS origin_node, @kind AS kind, @epochHlc AS epoch_hlc, @epochOrigin AS epoch_origin) o;
        """;

    private readonly union DominanceOutcome(bool, StorageFailure);

    private static async ValueTask<ApplyRemoteOpOutcome> RecordSupersededAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        OpLogEntry entry,
        long existingHlc,
        string existingOrigin,
        string now,
        CancellationToken cancellationToken)
    {
        return await IncomingDominatedAsync(conn, tx, entry, cancellationToken).ConfigureAwait(false) switch
        {
            true => await RecordDominatedAsync(conn, tx, entry, existingHlc, existingOrigin, now, cancellationToken).ConfigureAwait(false),
            false => await AppendSupersededAsync(conn, tx, entry, existingHlc, existingOrigin, now, cancellationToken).ConfigureAwait(false),
            StorageFailure failure => failure,
        };
    }

    private static async ValueTask<ApplyRemoteOpOutcome> RecordDominatedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        OpLogEntry entry,
        long existingHlc,
        string existingOrigin,
        string now,
        CancellationToken cancellationToken) =>
        await OpLogWriter.RecordOriginHlcAsync(conn, tx, entry.OriginNode, entry.Hlc, now, cancellationToken).ConfigureAwait(false) switch
        {
            int => new RemoteOpSuperseded(entry.OpId, 0, existingHlc, existingOrigin),
            SqliteUniqueViolation u => new StorageFailure(u.Detail),
            SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
            SqliteConstraintViolation c => new StorageFailure(c.Detail),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };

    private static async ValueTask<ApplyRemoteOpOutcome> AppendSupersededAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        OpLogEntry entry,
        long existingHlc,
        string existingOrigin,
        string now,
        CancellationToken cancellationToken)
    {
        var appended = await OpLogWriter.AppendAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false);
        return appended switch
        {
            OpLogEntry recorded => await MarkSupersededAsync(conn, tx, entry.OpId, recorded.Seq, existingHlc, existingOrigin, cancellationToken).ConfigureAwait(false),
            SqliteUniqueViolation => new RemoteOpDuplicate(entry.OpId),
            SqliteForeignKeyViolation fk => new RemoteOpDeferred(entry.OpId, fk.Detail),
            SqliteConstraintViolation c => Invalid(entry, c.Detail),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<ApplyRemoteOpOutcome> MarkSupersededAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string opId,
        long seq,
        long existingHlc,
        string existingOrigin,
        CancellationToken cancellationToken)
    {
        var marked = await SqliteAdapter.ExecuteAsync(conn, tx, ReplicationSchema.MarkSupersededSql, [("@seq", seq)], cancellationToken).ConfigureAwait(false);
        return marked switch
        {
            int => new RemoteOpSuperseded(opId, seq, existingHlc, existingOrigin),
            SqliteUniqueViolation u => new StorageFailure(u.Detail),
            SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
            SqliteConstraintViolation c => new StorageFailure(c.Detail),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<DominanceOutcome> IncomingDominatedAsync(SqliteConnection conn, SqliteTransaction tx, OpLogEntry entry, CancellationToken cancellationToken)
    {
        if (entry.DocId is null || entry.Kind is not (OpLogKinds.DocumentInsert or OpLogKinds.DocumentUpdate or OpLogKinds.DocumentUpsert))
        {
            return false;
        }

        var found = await SqliteAdapter.ScalarAsync(
            conn,
            tx,
            IncomingDominatedSql,
            [
                ("@collection", entry.Collection),
                ("@docId", entry.DocId),
                ("@hlc", entry.Hlc),
                ("@origin", entry.OriginNode),
                ("@kind", entry.Kind),
                ("@epochHlc", entry.Epoch?.Hlc),
                ("@epochOrigin", entry.Epoch?.OriginNode),
                ("@insert", OpLogKinds.DocumentInsert),
                ("@update", OpLogKinds.DocumentUpdate),
                ("@upsert", OpLogKinds.DocumentUpsert),
            ],
            cancellationToken).ConfigureAwait(false);
        return found switch
        {
            SqliteScalarValue value => value.Value is long flag && flag != 0,
            SqliteUniqueViolation u => new StorageFailure(u.Detail),
            SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
            SqliteConstraintViolation c => new StorageFailure(c.Detail),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }
}
