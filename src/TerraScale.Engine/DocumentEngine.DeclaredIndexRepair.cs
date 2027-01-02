using Microsoft.Data.Sqlite;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private readonly record struct DeclaredIndexRebuilt(long RowsScanned, long RowsAfter, long LastSeq, IReadOnlyList<EvictedDocument> Evicted, int Reinstated);

    private readonly record struct RepairRefused(string Reason);

    private readonly record struct DuplicateRow(string Id, long Hlc, string Origin, long Group);

    private readonly record struct EvictionPlan(IReadOnlyList<EvictedDocument> Evicted, IReadOnlyList<DisplacedLoser> Displaced);

    private readonly record struct DisplacedLoser(DisplacedRow Row, string WinnerId);

    private readonly union DeclaredIndexRebuildOutcome(DeclaredIndexRebuilt, RepairRefused);

    private readonly union EvictionOutcome(EvictionPlan, RepairRefused);

    private readonly union ReinstatedOutcome(int, RepairRefused);

    private async ValueTask<DefaultIndexStepOutcome> RepairDeclaredIndexAsync(
        SqliteConnection conn,
        string databaseKey,
        DeclaredIndexRebuild rebuild,
        long started,
        CancellationToken cancellationToken)
    {
        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        await using var tx = conn.BeginTransaction();
        var rebuilt = await RebuildDeclaredIndexAsync(conn, tx, rebuild, now, cancellationToken).ConfigureAwait(false);
        return rebuilt switch
        {
            DeclaredIndexRebuilt result => CompleteRepair(
                databaseKey,
                rebuild,
                result,
                started,
                await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false)),
            RepairRefused refused => Blocked(databaseKey, rebuild, refused.Reason),
        };
    }

    private DefaultIndexStepOutcome CompleteRepair(string databaseKey, DeclaredIndexRebuild rebuild, DeclaredIndexRebuilt result, long started, SqliteWriteOutcome committed) =>
        committed switch
        {
            int => CompleteCommittedRepair(databaseKey, rebuild, result, started),
            SqliteUniqueViolation or SqliteForeignKeyViolation or SqliteConstraintViolation or SqliteBusy or SqliteStorageFailure =>
                Blocked(databaseKey, rebuild, $"commit failed: {Refused(committed).Reason}"),
        };

    private DeclaredIndexRepaired CompleteCommittedRepair(string databaseKey, DeclaredIndexRebuild rebuild, DeclaredIndexRebuilt result, long started)
    {
        if (result.Evicted.Count > 0)
        {
            _hot.Peek(databaseKey)?.SetDisplacedUniquesState(2);
        }

        if (result.Evicted.Count > 0 || result.Reinstated > 0)
        {
            RaiseDatabaseRestored(new DatabaseRestoredEvent(databaseKey, GetCachedRestoreEpoch(databaseKey), result.LastSeq));
        }

        return new DeclaredIndexRepaired(
            databaseKey,
            rebuild.Schema.Name,
            rebuild.Index.Name,
            result.RowsScanned,
            result.RowsAfter,
            timeProvider.GetElapsedTime(started),
            result.Evicted,
            result.Reinstated);
    }

    private static DeclaredIndexBlocked Blocked(string databaseKey, DeclaredIndexRebuild rebuild, string reason) =>
        new(databaseKey, rebuild.Schema.Name, rebuild.Index.Name, reason, rebuild.RetryOnCollections);

    private static async ValueTask<DeclaredIndexRebuildOutcome> RebuildDeclaredIndexAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        DeclaredIndexRebuild rebuild,
        string now,
        CancellationToken cancellationToken)
    {
        return await CountTableRowsAsync(conn, tx, rebuild.Schema.Name, cancellationToken).ConfigureAwait(false) switch
        {
            long rows => await RebuildCountedAsync(conn, tx, rebuild, rows, now, cancellationToken).ConfigureAwait(false),
            RepairRefused refused => refused,
        };
    }

    private static async ValueTask<DeclaredIndexRebuildOutcome> RebuildCountedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        DeclaredIndexRebuild rebuild,
        long rows,
        string now,
        CancellationToken cancellationToken)
    {
        var written = await RunWriteStepsAsync(
            [
                () => SqliteAdapter.ExecuteAsync(conn, tx, DefaultIndexes.DropSql(rebuild.SqliteName), [], cancellationToken),
                () => SqliteAdapter.ExecuteAsync(conn, tx, rebuild.Sql, [], cancellationToken),
            ],
            0).ConfigureAwait(false);
        return written switch
        {
            int => await FinishRebuildAsync(conn, tx, rebuild, rows, new EvictionPlan([], []), now, cancellationToken).ConfigureAwait(false),
            SqliteUniqueViolation when rebuild.Index.Unique => await EvictDuplicatesAsync(conn, tx, rebuild, now, cancellationToken).ConfigureAwait(false) switch
            {
                EvictionPlan plan => await CreateAfterEvictionAsync(conn, tx, rebuild, rows, plan, now, cancellationToken).ConfigureAwait(false),
                RepairRefused refused => refused,
            },
            SqliteUniqueViolation or SqliteForeignKeyViolation or SqliteConstraintViolation or SqliteBusy or SqliteStorageFailure => Refused(written),
        };
    }

    private static async ValueTask<DeclaredIndexRebuildOutcome> CreateAfterEvictionAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        DeclaredIndexRebuild rebuild,
        long rows,
        EvictionPlan plan,
        string now,
        CancellationToken cancellationToken)
    {
        var created = await SqliteAdapter.ExecuteAsync(conn, tx, rebuild.Sql, [], cancellationToken).ConfigureAwait(false);
        return created switch
        {
            int => await FinishRebuildAsync(conn, tx, rebuild, rows, plan, now, cancellationToken).ConfigureAwait(false),
            SqliteUniqueViolation u => new RepairRefused($"duplicates remain after resolution: {u.Detail}"),
            SqliteForeignKeyViolation or SqliteConstraintViolation or SqliteBusy or SqliteStorageFailure => Refused(created),
        };
    }

    private static async ValueTask<DeclaredIndexRebuildOutcome> FinishRebuildAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        DeclaredIndexRebuild rebuild,
        long rows,
        EvictionPlan plan,
        string now,
        CancellationToken cancellationToken)
    {
        if (plan.Evicted.Count == 0)
        {
            return new DeclaredIndexRebuilt(rows, rows, 0, [], 0);
        }

        var marked = await OpLogApplier.MarkDisplacedUniquesAsync(conn, tx, slot: null, cancellationToken).ConfigureAwait(false);
        if (marked is not int)
        {
            return Refused(marked);
        }

        return await ReinstateDisplacedLosersAsync(conn, tx, rebuild.Schema, plan.Displaced, now, cancellationToken).ConfigureAwait(false) switch
        {
            int count => await RecountAfterRepairAsync(conn, tx, rebuild, rows, plan, count, cancellationToken).ConfigureAwait(false),
            RepairRefused refused => refused,
        };
    }

    private static async ValueTask<DeclaredIndexRebuildOutcome> RecountAfterRepairAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        DeclaredIndexRebuild rebuild,
        long rows,
        EvictionPlan plan,
        int count,
        CancellationToken cancellationToken)
    {
        var after = await CountTableRowsAsync(conn, tx, rebuild.Schema.Name, cancellationToken).ConfigureAwait(false);
        return after switch
        {
            long rowsAfter => await ReadOpLogStatsAsync(conn, tx, cancellationToken).ConfigureAwait(false) switch
            {
                OpLogStats stats => new DeclaredIndexRebuilt(rows, rowsAfter, stats.LastSeq, plan.Evicted, count),
                StorageFailure f => new RepairRefused(f.Detail),
            },
            RepairRefused refused => refused,
        };
    }

    private static async ValueTask<EvictionOutcome> EvictDuplicatesAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        DeclaredIndexRebuild rebuild,
        string now,
        CancellationToken cancellationToken)
    {
        var keys = new List<string>(rebuild.Index.Fields.Count);
        foreach (var field in rebuild.Index.Fields)
        {
            var failed = SchemaCompiler.ResolveFieldExpression(rebuild.Schema, field, "e", wrapJson: true) switch
            {
                FieldExpression expression => AddKey(keys, expression.Sql),
                FieldPathError error => error.Message,
            };
            if (failed is not null)
            {
                return new RepairRefused(failed);
            }
        }

        var listed = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            DefaultIndexes.DuplicateKeysSql(Identifiers.CollectionTable(rebuild.Schema.Name), keys),
            [("@collection", rebuild.Schema.Name)],
            static reader => new DuplicateRow(reader.GetString(0), reader.GetInt64(1), reader.GetString(2), reader.GetInt64(3)),
            cancellationToken).ConfigureAwait(false);
        return listed switch
        {
            IReadOnlyList<DuplicateRow> duplicates => await LoadSchemasAsync(conn, tx, cancellationToken).ConfigureAwait(false) switch
            {
                Dictionary<string, CollectionDefinition> schemas => await EvictLosersAsync(conn, tx, schemas, rebuild.Schema, duplicates, cancellationToken).ConfigureAwait(false),
                StorageFailure f => new RepairRefused(f.Detail),
            },
            SqliteBusy b => new RepairRefused(b.Detail),
            SqliteStorageFailure f => new RepairRefused(f.Detail),
        };
    }

    private static string? AddKey(List<string> keys, string key)
    {
        keys.Add(key);
        return null;
    }

    private static async ValueTask<EvictionOutcome> EvictLosersAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        CollectionDefinition schema,
        IReadOnlyList<DuplicateRow> duplicates,
        CancellationToken cancellationToken)
    {
        var reinstates = OpLogApplier.UniqueGroupCount(schema) >= 2;
        var evicted = new List<EvictedDocument>(duplicates.Count / 2);
        var displaced = new List<DisplacedLoser>();
        for (var start = 0; start < duplicates.Count;)
        {
            var end = start + 1;
            var winner = duplicates[start];
            while (end < duplicates.Count && duplicates[end].Group == winner.Group)
            {
                var candidate = duplicates[end];
                if (OpLogApplier.IncomingBeats(candidate.Hlc, candidate.Origin, candidate.Id, winner.Hlc, winner.Origin, winner.Id))
                {
                    winner = candidate;
                }

                end++;
            }

            for (var i = start; i < end; i++)
            {
                var loser = duplicates[i];
                if (string.Equals(loser.Id, winner.Id, StringComparison.Ordinal))
                {
                    continue;
                }

                var captureFailed = reinstates
                    ? await OpLogApplier.CaptureUniqueValuesAsync(conn, tx, schema, loser.Id, cancellationToken).ConfigureAwait(false) switch
                    {
                        DisplacedRow row => Keep(displaced, new DisplacedLoser(row, winner.Id)),
                        StorageFailure f => f.Detail,
                    }
                    : null;
                if (captureFailed is not null)
                {
                    return new RepairRefused(captureFailed);
                }

                var children = new List<string>();
                var removed = await OpLogApplier.EvictLosingRowAsync(
                    conn,
                    tx,
                    schemas,
                    schema,
                    winner.Hlc,
                    winner.Origin,
                    loser.Id,
                    new DocVersionRecord(loser.Hlc, loser.Origin),
                    cancellationToken,
                    children).ConfigureAwait(false);
                var removeFailure = removed switch
                {
                    int => (RepairRefused?)null,
                    SqliteForeignKeyViolation fk => new RepairRefused($"evicting {loser.Id}, which loses to {winner.Id} under the replication winner rule, is blocked: {await DescribeRestrictionAsync(conn, tx, schemas, schema.Name, loser.Id, children, cancellationToken).ConfigureAwait(false)} ({fk.Detail})"),
                    SqliteUniqueViolation or SqliteConstraintViolation or SqliteBusy or SqliteStorageFailure => Refused(removed),
                };
                if (removeFailure is { } failedRemove)
                {
                    return failedRemove;
                }

                evicted.Add(new EvictedDocument(loser.Id, children));
            }

            start = end;
        }

        return new EvictionPlan(evicted, displaced);
    }

    private static string? Keep(List<DisplacedLoser> displaced, DisplacedLoser loser)
    {
        displaced.Add(loser);
        return null;
    }

    private static async ValueTask<string> DescribeRestrictionAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        string collection,
        string loserId,
        List<string> children,
        CancellationToken cancellationToken)
    {
        var targets = new List<(string Collection, string Id)> { (collection, loserId) };
        foreach (var child in children)
        {
            var slash = child.IndexOf('/', StringComparison.Ordinal);
            targets.Add((child[..slash], child[(slash + 1)..]));
        }

        foreach (var (targetCollection, targetId) in targets)
        {
            foreach (var referencing in schemas.Values.OrderBy(static s => s.Name, StringComparer.Ordinal))
            {
                foreach (var field in referencing.Fields)
                {
                    if (field.Type != FieldType.Ref || field.OnDelete != OnDeleteAction.Restrict || !string.Equals(field.RefCollection, targetCollection, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var found = await SqliteAdapter.QueryAsync(
                        conn,
                        tx,
                        DefaultIndexes.RestrictingChildSql(referencing.Name, field.Name),
                        [("@id", targetId)],
                        static reader => reader.GetString(0),
                        cancellationToken).ConfigureAwait(false);
                    if (found is IReadOnlyList<string> { Count: > 0 } ids)
                    {
                        return $"document {referencing.Name}/{ids[0]} references {targetCollection}/{targetId} through {field.Name} with onDelete Restrict";
                    }
                }
            }
        }

        return $"a restricting reference to {collection}/{loserId} or to one of its cascaded children";
    }

    private static async ValueTask<CountedRowsOutcome> CountTableRowsAsync(SqliteConnection conn, SqliteTransaction tx, string collection, CancellationToken cancellationToken)
    {
        var counted = await SqliteAdapter.ScalarAsync(conn, tx, DefaultIndexes.CountRowsSql(Identifiers.CollectionTable(collection)), [], cancellationToken).ConfigureAwait(false);
        return counted switch
        {
            SqliteScalarValue { Value: long rows } => rows,
            SqliteScalarValue => 0L,
            SqliteUniqueViolation or SqliteForeignKeyViolation or SqliteConstraintViolation or SqliteBusy or SqliteStorageFailure => new RepairRefused(ScalarDetail(counted)),
        };
    }

    private readonly union CountedRowsOutcome(long, RepairRefused);

    private static string ScalarDetail(SqliteScalarOutcome outcome) => outcome switch
    {
        SqliteScalarValue value => $"unexpected value {value.Value}",
        SqliteUniqueViolation u => u.Detail,
        SqliteForeignKeyViolation fk => fk.Detail,
        SqliteConstraintViolation c => c.Detail,
        SqliteBusy b => b.Detail,
        SqliteStorageFailure f => f.Detail,
    };

    private static RepairRefused Refused(SqliteWriteOutcome failed) => new(failed switch
    {
        int rows => $"unexpected success ({rows} rows)",
        SqliteUniqueViolation u => u.Detail,
        SqliteForeignKeyViolation fk => fk.Detail,
        SqliteConstraintViolation c => c.Detail,
        SqliteBusy b => b.Detail,
        SqliteStorageFailure f => f.Detail,
    });
}
