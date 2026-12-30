using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const string DroppedFieldsSql = "SELECT payload FROM _ts_oplog WHERE collection = @collection AND kind = 'col_drop_field';";

    private const string UnappliedSql = """
        SELECT EXISTS (SELECT 1 FROM _ts_deferred_ops WHERE op_id IN (SELECT value FROM json_each(@ids)))
            OR EXISTS (SELECT 1 FROM _ts_dead_letters WHERE op_id IN (SELECT value FROM json_each(@ids)));
        """;

    public ValueTask<ApplyRemoteBatchOutcome> ApplyRemoteBatchAsync(
        string databaseKey,
        IReadOnlyList<OpLogEntry> entries,
        long sourceRestoreEpoch,
        string? sourcePeerNode = null,
        PeerCursorAdvance cursorAdvance = PeerCursorAdvance.ToLastProcessed,
        IReadOnlyList<OpLogSkip>? skipped = null,
        CancellationToken cancellationToken = default) =>
        NeedsStrongPath(databaseKey)
            ? ApplyFittedAsync(databaseKey, entries, sourceRestoreEpoch, sourcePeerNode, cursorAdvance, skipped, confirmed: false, cancellationToken)
            : ApplyRemoteEntriesAsync(databaseKey, entries, sourceRestoreEpoch, sourcePeerNode, cursorAdvance, skipped, cancellationToken);

    public ValueTask<ApplyRemoteBatchOutcome> ApplyConfirmedBatchAsync(
        string databaseKey, IReadOnlyList<OpLogEntry> entries, long sourceRestoreEpoch, string? sourcePeerNode, CancellationToken cancellationToken = default) =>
        ApplyFittedAsync(databaseKey, entries, sourceRestoreEpoch, sourcePeerNode, PeerCursorAdvance.ToLastProcessed, null, confirmed: true, cancellationToken);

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

    private async ValueTask<ApplyRemoteBatchOutcome> ApplyFittedAsync(
        string databaseKey,
        IReadOnlyList<OpLogEntry> entries,
        long sourceRestoreEpoch,
        string? sourcePeerNode,
        PeerCursorAdvance cursorAdvance,
        IReadOnlyList<OpLogSkip>? skipped,
        bool confirmed,
        CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _strongCommits) is not { } strong || await strong.IsStrongAsync(databaseKey, cancellationToken).ConfigureAwait(false) is not true)
        {
            return await ApplyRemoteEntriesAsync(databaseKey, entries, sourceRestoreEpoch, sourcePeerNode, cursorAdvance, skipped, cancellationToken).ConfigureAwait(false);
        }

        var fitted = await FitDroppedFieldsAsync(databaseKey, entries, checkReferences: false, cancellationToken).ConfigureAwait(false);
        var outcome = await ApplyRemoteEntriesAsync(databaseKey, fitted, sourceRestoreEpoch, sourcePeerNode, cursorAdvance, skipped, cancellationToken).ConfigureAwait(false);
        if (outcome is not ApplyRemoteBatchResult first || first.ParkedCount + first.InvalidCount == 0)
        {
            return outcome;
        }

        var again = await FitDroppedFieldsAsync(databaseKey, fitted, checkReferences: confirmed, cancellationToken).ConfigureAwait(false);
        var changed = again.Where((entry, i) => !ReferenceEquals(entry, fitted[i])).ToArray();
        if (changed.Length == 0
            || await ApplyRemoteEntriesAsync(databaseKey, changed, sourceRestoreEpoch, null, cursorAdvance, null, cancellationToken).ConfigureAwait(false) is not ApplyRemoteBatchResult repaired)
        {
            return outcome;
        }

        var open = Math.Max(0, first.ParkedCount + first.InvalidCount - repaired.AppliedCount - repaired.SupersededCount);
        return first with
        {
            AppliedCount = first.AppliedCount + repaired.AppliedCount,
            SupersededCount = first.SupersededCount + repaired.SupersededCount,
            AppliedEntries = [.. first.AppliedEntries, .. repaired.AppliedEntries],
            ParkedCount = Math.Min(first.ParkedCount, open),
            InvalidCount = open - Math.Min(first.ParkedCount, open),
        };
    }

    private async ValueTask<IReadOnlyList<OpLogEntry>> FitDroppedFieldsAsync(string databaseKey, IReadOnlyList<OpLogEntry> entries, bool checkReferences, CancellationToken cancellationToken)
    {
        Dictionary<string, HashSet<string>>? drops = null;
        OpLogEntry[]? fitted = null;
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i] is not { } entry || !IsDocumentKind(entry.Kind) || string.Equals(entry.Kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal))
            {
                continue;
            }

            drops ??= new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            if (!drops.TryGetValue(entry.Collection, out var dropped))
            {
                dropped = await ReadDroppedFieldsAsync(databaseKey, entry.Collection, cancellationToken).ConfigureAwait(false);
                drops[entry.Collection] = dropped;
            }

            if (dropped.Count == 0 || await GetCollectionAsync(databaseKey, entry.Collection, cancellationToken).ConfigureAwait(false) is not CollectionDefinition schema)
            {
                continue;
            }

            var next = await FitEntryAsync(databaseKey, entry, schema, dropped, checkReferences, cancellationToken).ConfigureAwait(false);
            if (!ReferenceEquals(next, entry))
            {
                fitted ??= [.. entries];
                fitted[i] = next;
            }
        }

        return fitted ?? entries;
    }

    private async ValueTask<HashSet<string>> ReadDroppedFieldsAsync(string databaseKey, string collection, CancellationToken cancellationToken)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (await OpenLocalAsync(databaseKey, cancellationToken).ConfigureAwait(false) is not SqliteConnection conn)
        {
            return names;
        }

        await using (conn)
        {
            var rows = await SqliteAdapter.QueryAsync(
                conn, transaction: null, DroppedFieldsSql, [("@collection", collection)], static reader => reader.GetString(0), cancellationToken).ConfigureAwait(false);
            if (rows is IReadOnlyList<string> payloads)
            {
                foreach (var payload in payloads)
                {
                    if (EngineJson.ParseCollectionDropField(payload) is CollectionDropFieldPayload drop)
                    {
                        names.Add(drop.FieldName);
                    }
                }
            }
        }

        return names;
    }

    private async ValueTask<OpLogEntry> FitEntryAsync(
        string databaseKey, OpLogEntry entry, CollectionDefinition schema, HashSet<string> dropped, bool checkReferences, CancellationToken cancellationToken)
    {
        if (JsonNode.Parse(entry.Payload) is not JsonObject snapshot || snapshot["data"] is not JsonObject data)
        {
            return entry;
        }

        List<string>? stale = null;
        foreach (var (name, value) in data)
        {
            if (dropped.Contains(name) && !await FitsAsync(databaseKey, schema, name, value, checkReferences, cancellationToken).ConfigureAwait(false))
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
        string databaseKey, CollectionDefinition schema, string name, JsonNode? value, bool checkReferences, CancellationToken cancellationToken)
    {
        if (schema.Fields.FirstOrDefault(field => string.Equals(field.Name, name, StringComparison.Ordinal)) is not { } field)
        {
            return schema.Mode != CollectionMode.Schema;
        }

        if (DocumentCodec.CoerceField(field, JsonSerializer.SerializeToElement(value, EngineJson.Options)) is not DocumentCodec.CoercedValue)
        {
            return false;
        }

        return !checkReferences || field.RefCollection is not { } target || value?.GetValueKind() is not JsonValueKind.String
            || await GetDocumentAsync(databaseKey, target, value.GetValue<string>(), cancellationToken: cancellationToken).ConfigureAwait(false) is not (DocumentNotFound or CollectionNotFound);
    }
}
