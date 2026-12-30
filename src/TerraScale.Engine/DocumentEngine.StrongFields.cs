using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const string DroppedFieldsSql = "SELECT payload, hlc FROM _ts_oplog WHERE collection = @collection AND kind = 'col_drop_field';";

    private const string UnappliedSql = """
        SELECT EXISTS (
            SELECT 1 FROM json_each(@ids) wanted
            WHERE NOT EXISTS (SELECT 1 FROM _ts_oplog o WHERE o.op_id = wanted.value)
              AND (EXISTS (SELECT 1 FROM _ts_deferred_ops d WHERE d.op_id = wanted.value)
                OR EXISTS (SELECT 1 FROM _ts_dead_letters l WHERE l.op_id = wanted.value)));
        """;

    private const string RereadPeerSql = """
        DELETE FROM _ts_meta WHERE substr(key, 1, 13) = 'queues_taken:' AND substr(key, -length(@peer) - 1) = ':' || @peer;
        UPDATE _ts_peer_cursors SET last_seq = 0 WHERE peer_node = @peer;
        """;

    private const string OpenOperationsSql = """
        WITH waiting AS (
            SELECT op_id, source_seq, origin_node, hlc, kind, collection, doc_id, payload, created_at, epoch_hlc, epoch_origin FROM _ts_deferred_ops
            UNION
            SELECT op_id, source_seq, origin_node, hlc, kind, collection, doc_id, payload, created_at, epoch_hlc, epoch_origin FROM _ts_dead_letters
            WHERE origin_node IS NOT NULL AND kind IS NOT NULL AND collection IS NOT NULL AND payload IS NOT NULL AND created_at IS NOT NULL)
        SELECT op_id, source_seq, origin_node, hlc, kind, collection, doc_id, payload, created_at, epoch_hlc, epoch_origin FROM waiting w
        WHERE NOT EXISTS (SELECT 1 FROM _ts_oplog o WHERE o.op_id = w.op_id)
          AND NOT EXISTS (SELECT 1 FROM _ts_doc_versions v WHERE v.collection = w.collection AND v.doc_id = w.doc_id AND v.hlc >= w.hlc)
          AND w.origin_node NOT IN (SELECT value FROM json_each(@elsewhere))
        ORDER BY hlc, op_id;
        """;

    public async ValueTask<IReadOnlyList<OpLogEntry>?> ReadOpenOperationsAsync(string databaseKey, IReadOnlyList<string> elsewhere, CancellationToken cancellationToken = default)
    {
        if (await OpenLocalAsync(databaseKey, cancellationToken).ConfigureAwait(false) is not SqliteConnection conn)
        {
            return null;
        }

        await using (conn)
        {
            var rows = await SqliteAdapter.QueryAsync(
                conn,
                transaction: null,
                OpenOperationsSql,
                [("@elsewhere", JsonSerializer.Serialize(elsewhere, EngineJson.Options))],
                static reader => new OpLogEntry(
                    reader.GetInt64(1), reader.GetString(0), reader.GetString(2), reader.GetInt64(3), reader.GetString(4), reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6), reader.GetString(7), reader.GetString(8))
                {
                    Epoch = reader.IsDBNull(9) || reader.IsDBNull(10) ? null : new CollectionEpoch(reader.GetInt64(9), reader.GetString(10)),
                },
                cancellationToken).ConfigureAwait(false);
            return rows is IReadOnlyList<OpLogEntry> open ? open : null;
        }
    }

    public async ValueTask<ApplyRemoteBatchOutcome> ApplyWithoutDroppedFieldsAsync(
        string databaseKey, IReadOnlyList<OpLogEntry> entries, long sourceRestoreEpoch, string? sourcePeerNode, bool oneOrder, CancellationToken cancellationToken = default)
    {
        var outcome = await ApplyRemoteBatchAsync(databaseKey, entries, sourceRestoreEpoch, sourcePeerNode, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (outcome is not ApplyRemoteBatchResult { DeferredCount: 0 } first || first.ParkedCount + first.InvalidCount == 0)
        {
            return outcome;
        }

        var fitted = await FitDroppedFieldsAsync(databaseKey, entries, oneOrder, cancellationToken).ConfigureAwait(false);
        var changed = fitted.Where((entry, i) => !ReferenceEquals(entry, entries[i])).ToArray();
        if (changed.Length == 0)
        {
            return outcome;
        }

        var repaired = await ApplyRemoteBatchAsync(databaseKey, changed, sourceRestoreEpoch, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (repaired is not ApplyRemoteBatchResult { DeferredCount: 0, ParkedCount: 0, InvalidCount: 0 })
        {
            return outcome;
        }

        return await HasUnappliedAsync(databaseKey, [.. entries.Select(static entry => entry.OpId)], cancellationToken).ConfigureAwait(false)
            ? outcome
            : first with { ParkedCount = 0, InvalidCount = 0, AppliedCount = entries.Count };
    }

    public async ValueTask<StorageFailure?> RereadPeerAsync(string databaseKey, string peerNode, CancellationToken cancellationToken = default)
    {
        await using var gate = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return await OpenHotLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false) switch
        {
            HotConnectionScope scope => await RereadPeerAsync(scope, peerNode, cancellationToken).ConfigureAwait(false),
            SqliteBusy busy => StorageFailure.Busy(busy.Detail),
            SqliteStorageFailure failure => new StorageFailure(failure.Detail),
        };
    }

    private static async ValueTask<StorageFailure?> RereadPeerAsync(HotConnectionScope scope, string peerNode, CancellationToken cancellationToken)
    {
        using (scope)
        {
            return MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(
                scope.Connection, transaction: null, RereadPeerSql, [("@peer", peerNode)], cancellationToken).ConfigureAwait(false));
        }
    }

    public async ValueTask<bool> HasUnappliedAsync(string databaseKey, IReadOnlyList<string> opIds, CancellationToken cancellationToken = default)
    {
        if (await OpenLocalAsync(databaseKey, cancellationToken).ConfigureAwait(false) is not SqliteConnection conn)
        {
            return true;
        }

        await using (conn)
        {
            return await SqliteAdapter.ScalarAsync(
                conn, transaction: null, UnappliedSql, [("@ids", JsonSerializer.Serialize(opIds, EngineJson.Options))], cancellationToken).ConfigureAwait(false)
                is not SqliteScalarValue { Value: 0L };
        }
    }

    private async ValueTask<IReadOnlyList<OpLogEntry>> FitDroppedFieldsAsync(string databaseKey, IReadOnlyList<OpLogEntry> entries, bool oneOrder, CancellationToken cancellationToken)
    {
        Dictionary<string, Dictionary<string, long>>? drops = null;
        OpLogEntry[]? fitted = null;
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i] is not { } entry || !IsDocumentKind(entry.Kind) || string.Equals(entry.Kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal))
            {
                continue;
            }

            drops ??= new Dictionary<string, Dictionary<string, long>>(StringComparer.Ordinal);
            if (!drops.TryGetValue(entry.Collection, out var dropped))
            {
                dropped = await ReadDroppedFieldsAsync(databaseKey, entry.Collection, cancellationToken).ConfigureAwait(false);
                drops[entry.Collection] = dropped;
            }

            if (dropped.Count == 0 || await GetCollectionAsync(databaseKey, entry.Collection, cancellationToken).ConfigureAwait(false) is not CollectionDefinition schema)
            {
                continue;
            }

            var next = await FitEntryAsync(databaseKey, entry, schema, dropped, oneOrder, cancellationToken).ConfigureAwait(false);
            if (!ReferenceEquals(next, entry))
            {
                fitted ??= [.. entries];
                fitted[i] = next;
            }
        }

        return fitted ?? entries;
    }

    private async ValueTask<Dictionary<string, long>> ReadDroppedFieldsAsync(string databaseKey, string collection, CancellationToken cancellationToken)
    {
        var names = new Dictionary<string, long>(StringComparer.Ordinal);
        if (await OpenLocalAsync(databaseKey, cancellationToken).ConfigureAwait(false) is not SqliteConnection conn)
        {
            return names;
        }

        await using (conn)
        {
            var rows = await SqliteAdapter.QueryAsync(
                conn, transaction: null, DroppedFieldsSql, [("@collection", collection)], static reader => (Payload: reader.GetString(0), Hlc: reader.GetInt64(1)), cancellationToken).ConfigureAwait(false);
            if (rows is IReadOnlyList<(string Payload, long Hlc)> found)
            {
                foreach (var (payload, hlc) in found)
                {
                    if (EngineJson.ParseCollectionDropField(payload) is CollectionDropFieldPayload drop)
                    {
                        names[drop.FieldName] = Math.Max(hlc, names.GetValueOrDefault(drop.FieldName));
                    }
                }
            }
        }

        return names;
    }

    private async ValueTask<OpLogEntry> FitEntryAsync(
        string databaseKey, OpLogEntry entry, CollectionDefinition schema, Dictionary<string, long> dropped, bool oneOrder, CancellationToken cancellationToken)
    {
        if (JsonNode.Parse(entry.Payload) is not JsonObject snapshot || snapshot["data"] is not JsonObject data)
        {
            return entry;
        }

        List<string>? stale = null;
        foreach (var (name, value) in data)
        {
            if (dropped.TryGetValue(name, out var droppedAt) && (!oneOrder || droppedAt > entry.Hlc) && !await FitsAsync(databaseKey, schema, name, value, cancellationToken).ConfigureAwait(false))
            {
                (stale ??= []).Add(name);
            }
        }

        if (stale is null)
        {
            return entry;
        }

        foreach (var name in stale)
        {
            data.Remove(name);
        }

        return entry with { Payload = snapshot.ToJsonString(EngineJson.Options) };
    }

    private async ValueTask<bool> FitsAsync(
        string databaseKey, CollectionDefinition schema, string name, JsonNode? value, CancellationToken cancellationToken)
    {
        if (schema.Fields.FirstOrDefault(field => string.Equals(field.Name, name, StringComparison.Ordinal)) is not { } field)
        {
            return schema.Mode != CollectionMode.Schema;
        }

        if (DocumentCodec.CoerceField(field, JsonSerializer.SerializeToElement(value, EngineJson.Options)) is not DocumentCodec.CoercedValue)
        {
            return false;
        }

        return field.RefCollection is not { } target || value?.GetValueKind() is not JsonValueKind.String
            || await GetDocumentAsync(databaseKey, target, value.GetValue<string>(), cancellationToken: cancellationToken).ConfigureAwait(false) is not (DocumentNotFound or CollectionNotFound);
    }
}
