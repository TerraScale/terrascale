using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private readonly record struct OrphanWrite(OpLogEntry Entry, object?[] Values);

    private readonly record struct TakenRank(long Hlc, string Origin, string DocId);

    private readonly record struct OrphanPool(
        List<OrphanWrite> Writes,
        List<string> Fields,
        List<(string Name, int[] Columns)> Groups,
        Dictionary<string, Dictionary<string, List<int>>> ByGroup);

    private readonly union OrphanPoolOutcome(OrphanPool, RepairRefused);

    private readonly record struct RowPresent;

    private readonly record struct RowAbsent;

    private readonly union PresenceOutcome(RowPresent, RowAbsent, RepairRefused);

    private static async ValueTask<ReinstatedOutcome> ReinstateDisplacedLosersAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        IReadOnlyList<DisplacedLoser> displaced,
        string now,
        CancellationToken cancellationToken)
    {
        var schemaGroups = OpLogApplier.GetUniqueFieldGroups(schema);
        var fields = schemaGroups
            .SelectMany(static g => g)
            .Concat(displaced.SelectMany(static d => d.Row.Groups).SelectMany(static g => g.Fields))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (fields.Count == 0)
        {
            return 0;
        }

        var groups = schemaGroups
            .Select(group => (string.Join('\n', group), group.Select(field => fields.IndexOf(field)).ToArray()))
            .ToList();
        return await LoadSchemasAsync(conn, tx, cancellationToken).ConfigureAwait(false) switch
        {
            Dictionary<string, CollectionDefinition> schemas => await ReadOrphanPoolAsync(conn, tx, schema, fields, groups, cancellationToken).ConfigureAwait(false) switch
            {
                OrphanPool pool => await ReplayForLosersAsync(conn, tx, schemas, schema, displaced, pool, now, cancellationToken).ConfigureAwait(false),
                RepairRefused refused => refused,
            },
            StorageFailure f => new RepairRefused(f.Detail),
        };
    }

    private static async ValueTask<ReinstatedOutcome> ReplayForLosersAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        CollectionDefinition schema,
        IReadOnlyList<DisplacedLoser> displaced,
        OrphanPool pool,
        string now,
        CancellationToken cancellationToken)
    {
        var tally = new ReplayTally();
        var gone = new HashSet<string>(StringComparer.Ordinal);
        var taken = new Dictionary<string, Dictionary<string, TakenRank>>(StringComparer.Ordinal);
        var total = 0;
        var anyReinstated = false;
        foreach (var loser in displaced)
        {
            if (anyReinstated)
            {
                var presence = await ReadPresenceAsync(conn, tx, schema.Name, loser.Row.Id, cancellationToken).ConfigureAwait(false);
                if (presence is RepairRefused presenceFailed)
                {
                    return presenceFailed;
                }

                var present = presence switch
                {
                    RowPresent => true,
                    RowAbsent => false,
                    RepairRefused => false,
                };
                if (present)
                {
                    var released = await OpLogApplier.ReinstateReleasedAsync(conn, tx, schema, loser.Row, loser.WinnerId, now, cancellationToken).ConfigureAwait(false);
                    if (released is StorageFailure releaseFailed)
                    {
                        return new RepairRefused(releaseFailed.Detail);
                    }

                    var releasedCount = released switch
                    {
                        RowsReinstated rows => rows.Count,
                        StorageFailure => 0,
                    };
                    if (releasedCount > 0)
                    {
                        total += releasedCount;
                        var refreshed = await RefreshPoolAsync(conn, tx, schema, pool, gone, taken, cancellationToken).ConfigureAwait(false);
                        if (refreshed is RepairRefused refreshFailed)
                        {
                            return refreshFailed;
                        }

                        pool = refreshed switch
                        {
                            OrphanPool nextPool => nextPool,
                            RepairRefused => pool,
                        };
                    }

                    continue;
                }
            }

            var candidateIndexes = CandidateIndexesFor(pool, gone, taken, loser);
            if (candidateIndexes.Count == 0)
            {
                continue;
            }

            var single = new OpLogEntry[1];
            for (var c = 0; c < candidateIndexes.Count; c++)
            {
                var write = pool.Writes[candidateIndexes[c]];
                if (write.Entry.DocId is not { } candidateId || gone.Contains(candidateId) || IsBeatenByTaken(pool, taken, write))
                {
                    continue;
                }

                var before = tally.Reinstated.Count;
                tally.ChangedOtherRows = false;
                single[0] = write.Entry;
                var replayed = await OpLogApplier.ReplayReleasedCandidatesAsync(conn, tx, schemas, schema, single, tally, now, cancellationToken).ConfigureAwait(false);
                if (replayed is StorageFailure replayFailed)
                {
                    return new RepairRefused(replayFailed.Detail);
                }

                var added = replayed switch
                {
                    RowsReinstated rows => rows.Count,
                    StorageFailure => 0,
                };

                if (added > 0)
                {
                    total += added;
                    anyReinstated = true;
                    RecordTaken(pool, taken, write);
                }

                for (var i = before; i < tally.Reinstated.Count; i++)
                {
                    gone.Add(tally.Reinstated[i]);
                }

                if (tally.ChangedOtherRows)
                {
                    var refreshed = await RefreshPoolAsync(conn, tx, schema, pool, gone, taken, cancellationToken).ConfigureAwait(false);
                    if (refreshed is RepairRefused refreshFailed)
                    {
                        return refreshFailed;
                    }

                    pool = refreshed switch
                    {
                        OrphanPool nextPool => nextPool,
                        RepairRefused => pool,
                    };

                    candidateIndexes = CandidateIndexesFor(pool, gone, taken, loser);
                    c = -1;
                }
            }
        }

        return total;
    }

    private static async ValueTask<OrphanPoolOutcome> RefreshPoolAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        OrphanPool pool,
        HashSet<string> gone,
        Dictionary<string, Dictionary<string, TakenRank>> taken,
        CancellationToken cancellationToken)
    {
        gone.Clear();
        taken.Clear();
        return await ReadOrphanPoolAsync(conn, tx, schema, pool.Fields, pool.Groups, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<PresenceOutcome> ReadPresenceAsync(SqliteConnection conn, SqliteTransaction tx, string collection, string id, CancellationToken cancellationToken)
    {
        var found = await SqliteAdapter.ScalarAsync(conn, tx, DefaultIndexes.RowPresentSql(Identifiers.CollectionTable(collection)), [("@id", id)], cancellationToken).ConfigureAwait(false);
        return found switch
        {
            SqliteScalarValue { Value: long present } when present != 0 => new RowPresent(),
            SqliteScalarValue => new RowAbsent(),
            SqliteUniqueViolation or SqliteForeignKeyViolation or SqliteConstraintViolation or SqliteBusy or SqliteStorageFailure => new RepairRefused(ScalarDetail(found)),
        };
    }

    private static async ValueTask<OrphanPoolOutcome> ReadOrphanPoolAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        List<string> fields,
        List<(string Name, int[] Columns)> groups,
        CancellationToken cancellationToken) =>
        await OpLogApplier.ReadIncarnationBoundsAsync(conn, tx, schema.Name, cancellationToken).ConfigureAwait(false) switch
        {
            IncarnationBounds bounds => await QueryOrphanPoolAsync(conn, tx, schema, fields, groups, bounds, cancellationToken).ConfigureAwait(false),
            StorageFailure f => new RepairRefused(f.Detail),
        };

    private static async ValueTask<OrphanPoolOutcome> QueryOrphanPoolAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        List<string> fields,
        List<(string Name, int[] Columns)> groups,
        IncarnationBounds bounds,
        CancellationToken cancellationToken)
    {
        var width = fields.Count;
        var listed = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            DefaultIndexes.OrphanWritesSql(schema, fields),
            DefaultIndexes.OrphanWritesParameters(schema.Name, bounds),
            reader => ReadOrphanWrite(reader, width),
            cancellationToken).ConfigureAwait(false);
        return listed switch
        {
            IReadOnlyList<OrphanWrite> found => new OrphanPool(found.ToList(), fields, groups, new Dictionary<string, Dictionary<string, List<int>>>(StringComparer.Ordinal)),
            SqliteBusy b => new RepairRefused(b.Detail),
            SqliteStorageFailure f => new RepairRefused(f.Detail),
        };
    }

    private static OrphanWrite ReadOrphanWrite(SqliteDataReader reader, int width)
    {
        var entry = OpLogApplier.ReadStoredEntry(reader);
        var values = new object?[width];
        for (var i = 0; i < width; i++)
        {
            values[i] = reader.IsDBNull(i + 11) ? null : reader.GetValue(i + 11);
        }

        return new OrphanWrite(entry, values);
    }

    private static List<int> CandidateIndexesFor(OrphanPool pool, HashSet<string> gone, Dictionary<string, Dictionary<string, TakenRank>> taken, DisplacedLoser loser)
    {
        var picked = new HashSet<int>();
        foreach (var group in loser.Row.Groups)
        {
            if (ValuesKey(group.Values) is { } key && GroupIndex(pool, group.Fields).TryGetValue(key, out var hits))
            {
                picked.UnionWith(hits);
            }
        }

        var found = new List<int>(picked.Count);
        foreach (var i in picked)
        {
            var write = pool.Writes[i];
            if (write.Entry.DocId is { } id
                && !gone.Contains(id)
                && !string.Equals(id, loser.Row.Id, StringComparison.Ordinal)
                && !string.Equals(id, loser.WinnerId, StringComparison.Ordinal)
                && !IsBeatenByTaken(pool, taken, write))
            {
                found.Add(i);
            }
        }

        found.Sort((leftIdx, rightIdx) =>
        {
            var left = pool.Writes[leftIdx].Entry;
            var right = pool.Writes[rightIdx].Entry;
            return left.Hlc != right.Hlc
                ? right.Hlc.CompareTo(left.Hlc)
                : !string.Equals(left.OriginNode, right.OriginNode, StringComparison.Ordinal)
                    ? string.CompareOrdinal(right.OriginNode, left.OriginNode)
                    : string.CompareOrdinal(right.DocId, left.DocId);
        });
        return found;
    }

    private static bool IsBeatenByTaken(OrphanPool pool, Dictionary<string, Dictionary<string, TakenRank>> taken, OrphanWrite write)
    {
        if (taken.Count == 0 || write.Entry.DocId is not { } docId)
        {
            return false;
        }

        for (var g = 0; g < pool.Groups.Count; g++)
        {
            var (name, columns) = pool.Groups[g];
            if (!taken.TryGetValue(name, out var map))
            {
                continue;
            }

            if (ValuesKey(columns, write.Values) is { } key
                && map.TryGetValue(key, out var winner)
                && OpLogApplier.IncomingBeats(winner.Hlc, winner.Origin, winner.DocId, write.Entry.Hlc, write.Entry.OriginNode, docId))
            {
                return true;
            }
        }

        return false;
    }

    private static void RecordTaken(OrphanPool pool, Dictionary<string, Dictionary<string, TakenRank>> taken, OrphanWrite write)
    {
        if (write.Entry.DocId is not { } docId)
        {
            return;
        }

        var rank = new TakenRank(write.Entry.Hlc, write.Entry.OriginNode, docId);
        for (var g = 0; g < pool.Groups.Count; g++)
        {
            var (name, columns) = pool.Groups[g];
            if (ValuesKey(columns, write.Values) is not { } key)
            {
                continue;
            }

            if (!taken.TryGetValue(name, out var map))
            {
                map = new Dictionary<string, TakenRank>(StringComparer.Ordinal);
                taken[name] = map;
            }

            if (!map.TryGetValue(key, out var existing)
                || OpLogApplier.IncomingBeats(rank.Hlc, rank.Origin, rank.DocId, existing.Hlc, existing.Origin, existing.DocId))
            {
                map[key] = rank;
            }
        }
    }

    private static string? ValuesKey(int[] columns, object?[] values)
    {
        var key = new StringBuilder();
        for (var i = 0; i < columns.Length; i++)
        {
            var value = values[columns[i]];
            if (value is null)
            {
                return null;
            }

            var part = KeyPart(value);
            key.Append(part.Length.ToString(CultureInfo.InvariantCulture)).Append('|').Append(part);
        }

        return key.ToString();
    }

    private static Dictionary<string, List<int>> GroupIndex(OrphanPool pool, IReadOnlyList<string> groupFields)
    {
        var name = string.Join('\n', groupFields);
        if (pool.ByGroup.TryGetValue(name, out var index))
        {
            return index;
        }

        var columns = groupFields.Select(field => pool.Fields.IndexOf(field)).ToArray();
        index = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var i = 0; i < pool.Writes.Count; i++)
        {
            var values = pool.Writes[i].Values;
            if (ValuesKey(columns.Select(column => values[column]).ToArray()) is not { } key)
            {
                continue;
            }

            if (!index.TryGetValue(key, out var hits))
            {
                hits = [];
                index[key] = hits;
            }

            hits.Add(i);
        }

        pool.ByGroup[name] = index;
        return index;
    }

    private static string? ValuesKey(IReadOnlyList<object?> values)
    {
        var key = new StringBuilder();
        foreach (var value in values)
        {
            if (value is null)
            {
                return null;
            }

            var part = KeyPart(value);
            key.Append(part.Length.ToString(CultureInfo.InvariantCulture)).Append('|').Append(part);
        }

        return key.ToString();
    }

    private static string KeyPart(object value)
    {
        if (value is string text)
        {
            return "s" + text;
        }

        if (value is long whole)
        {
            return "n" + whole.ToString(CultureInfo.InvariantCulture);
        }

        if (value is double real)
        {
            return Math.Floor(real) == real && real >= long.MinValue && real < long.MaxValue
                ? "n" + ((long)real).ToString(CultureInfo.InvariantCulture)
                : "r" + real.ToString("R", CultureInfo.InvariantCulture);
        }

        return value is byte[] bytes ? "b" + Convert.ToBase64String(bytes) : "o" + Convert.ToString(value, CultureInfo.InvariantCulture);
    }
}
