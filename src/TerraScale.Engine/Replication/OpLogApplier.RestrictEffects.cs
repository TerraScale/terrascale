using Microsoft.Data.Sqlite;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine.Replication;

internal static partial class OpLogApplier
{
    private const string EnsureHeaderSql = """
        INSERT INTO _ts_delete_effects (
            parent_collection, parent_id, delete_hlc, delete_origin, child_collection, child_id, field,
            depth, ref_id, snapshot, child_hlc, child_origin, mark_hlc, mark_origin, stamp)
        VALUES (@collection, @docId, @deleteHlc, @deleteOrigin, '', '', '', 0, NULL, NULL, 0, '', 0, '', @stamp)
        ON CONFLICT DO NOTHING;
        """;

    private static async ValueTask<StorageFailure?> EnsureDeletedParentHeaderAsync(
        SqliteConnection conn, SqliteTransaction tx, string parentCollection, string parentId, DocVersionRecord parent, CancellationToken cancellationToken)
    {
        var latest = await ReadLatestParentWriteAsync(conn, tx, parentCollection, parentId, cancellationToken).ConfigureAwait(false);
        if (latest is SqliteBusy busy)
        {
            return StorageFailure.Busy(busy.Detail);
        }

        if (latest is SqliteStorageFailure failure)
        {
            return new StorageFailure(failure.Detail);
        }

        var stamp = latest is IReadOnlyList<OpLogEntry> { Count: > 0 } found && EngineJson.ParseDocumentSnapshot(found[0].Payload) is DocumentSnapshotPayload snapshot
            ? snapshot.CreatedAt
            : null;
        if (stamp is null)
        {
            return null;
        }

        var written = await SqliteAdapter.ExecuteAsync(
            conn,
            tx,
            EnsureHeaderSql,
            [("@collection", parentCollection), ("@docId", parentId), ("@deleteHlc", parent.Hlc), ("@deleteOrigin", parent.OriginNode), ("@stamp", stamp)],
            cancellationToken).ConfigureAwait(false);
        return EffectFailure(written, $"Delete record of '{parentCollection}/{parentId}' could not be kept.");
    }

    private static async ValueTask<StorageFailure?> CaptureRestrictLosersAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition parentSchema,
        string parentId,
        OpLogEntry entry,
        List<(CollectionDefinition Child, string Field)> edges,
        CancellationToken cancellationToken)
    {
        var effects = new DeleteEffects(parentSchema.Name, parentId, entry.Hlc, entry.OriginNode);
        var header = await SqliteAdapter.ExecuteAsync(
            conn, tx, DeleteEffectSql.Header(Identifiers.Quote(Identifiers.CollectionTable(parentSchema.Name))), effects.Parameters(), cancellationToken).ConfigureAwait(false);
        if (EffectFailure(header, $"Delete record of '{parentSchema.Name}/{parentId}' could not be kept.") is { } headerFailure)
        {
            return headerFailure;
        }

        for (var i = 0; i < edges.Count; i++)
        {
            var edge = new DeleteChildEdge(edges[i].Child, parentSchema.Name, edges[i].Field, cascade: true, searchable: false, statement: string.Empty);
            if (edge.CaptureCascadeSql is { } captureSql)
            {
                var captured = await SqliteAdapter.ExecuteAsync(conn, tx, captureSql, effects.Parameters(edge, parentId, 1), cancellationToken).ConfigureAwait(false);
                if (EffectFailure(captured, $"Restrict children of '{parentSchema.Name}/{parentId}' could not be kept.") is { } captureFailure)
                {
                    return captureFailure;
                }

                continue;
            }

            var read = await ReadCascadeChildrenAsync(conn, tx, edge, parentId, cancellationToken).ConfigureAwait(false);
            switch (read)
            {
                case SqliteBusy b:
                    return StorageFailure.Busy(b.Detail);
                case SqliteStorageFailure f:
                    return new StorageFailure(f.Detail);
                case IReadOnlyList<(string Id, string Snapshot, long Hlc, string Origin)> found:
                    for (var r = 0; r < found.Count; r++)
                    {
                        effects.Cascade(edge.Child.Name, found[r].Id, 1, found[r].Snapshot, found[r].Hlc, found[r].Origin);
                    }

                    break;
            }
        }

        var saved = await effects.SaveAsync(conn, tx, cancellationToken).ConfigureAwait(false);
        return EffectFailure(saved, $"Restrict children of '{parentSchema.Name}/{parentId}' could not be kept.");
    }

    private static ApplyRemoteOpOutcome WithResurrection(ApplyRemoteOpOutcome outcome, DeleteUndone? undone)
    {
        if (outcome is not RemoteOpApplied applied)
        {
            return outcome;
        }

        if (undone is not { } done || (done.Restored == 0 && done.Skipped == 0))
        {
            return applied with { ChangedOtherRows = true };
        }

        var merged = applied.Undone is { } earlier
            ? new DeleteUndone(earlier.Restored + done.Restored, earlier.Skipped + done.Skipped, [.. earlier.Collections.Union(done.Collections, StringComparer.Ordinal)])
            : done;
        return applied with { ChangedOtherRows = true, Undone = merged };
    }
}
