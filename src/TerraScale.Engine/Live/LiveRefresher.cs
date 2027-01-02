using System.Text;
using System.Text.Json;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine.Live;

public sealed record LiveBasis(LiveWatermark Through, LiveQuerySnapshot Snapshot, LiveSchemaState? Schema, TimeSpan Evaluation);

public sealed class LiveSchemaState
{
    internal LiveSchemaState(CompiledSchemaCatalog catalog, string token)
    {
        Catalog = catalog;
        Token = token;
    }

    internal CompiledSchemaCatalog Catalog { get; }

    internal string Token { get; }

    internal bool Matches(LiveSchemaState? other) =>
        other is not null && ReferenceEquals(Catalog, other.Catalog) && string.Equals(Token, other.Token, StringComparison.Ordinal);
}

internal sealed record LiveRefreshSource(sqlite3 Db, RawHandleState? State, byte[] NodeId, bool UniquesSettled);

internal sealed class LiveRefresher
{
    private const string CompactedThroughSql =
        $"SELECT COALESCE((SELECT CAST(value AS INTEGER) FROM _ts_meta WHERE key = '{DocumentEngine.CompactedThroughMetaKey}'), 0);";

    private const string EvictionsSql =
        $"SELECT EXISTS (SELECT 1 FROM _ts_meta WHERE key = '{OpLogApplier.DisplacedUniquesMetaKey}');";

    private const string CollectionHeadSql = "SELECT COALESCE(MAX(seq), 0) FROM _ts_oplog WHERE collection = ?1;";

    private readonly LiveRefreshSource _source;
    private readonly LiveWatermark _watermark;
    private readonly LiveSchemaState? _schema;
    private readonly CompiledSchemaCatalog _catalog;
    private readonly LiveLimits _limits;
    private readonly long _compactedThrough;
    private readonly Dictionary<string, long> _oldest = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LiveCollectionChanges> _changes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _heads = new(StringComparer.Ordinal);
    private bool? _evictedBefore;

    public LiveRefresher(
        LiveRefreshSource source,
        LiveWatermark watermark,
        CompiledSchemaCatalog catalog,
        LiveLimits limits,
        IReadOnlyDictionary<string, LiveQuerySpec> specs,
        IReadOnlyDictionary<string, LiveBasis> bases)
    {
        _source = source;
        _watermark = watermark;
        _catalog = catalog;
        _schema = ReadSchemaState(source, catalog);
        _limits = limits;
        _compactedThrough = bases.Count == 0 ? long.MaxValue : Scalar(CompactedThroughSql, null);
        foreach (var (key, basis) in bases)
        {
            if (specs.TryGetValue(key, out var spec) && Comparable(basis))
            {
                var since = basis.Through.Seq;
                _oldest[spec.Collection] = _oldest.TryGetValue(spec.Collection, out var oldest) ? Math.Min(oldest, since) : since;
            }
        }
    }

    public LiveSchemaState? Schema => _schema;

    public void ReadChanges(string collection)
    {
        if (_oldest.ContainsKey(collection))
        {
            _ = ChangesIn(collection);
        }
    }

    public bool StillCurrent(LiveQuerySpec spec, LiveBasis basis, CancellationToken cancellationToken)
    {
        var (root, query, aggregate, search, _, _, _, _) = spec;
        var (_, _, _, _, _, offset, cursor, _) = query ?? new QueryRequest();
        if (!Comparable(basis)
            || offset != 0
            || cursor is not null
            || aggregate is not null
            || search is not null
            || !_catalog.TryGetCollection(root, out var compiled)
            || LiveDependencyAnalyzer.ReadsBesideRoot(spec, _catalog.Schemas) is not { } beside)
        {
            return false;
        }

        var since = basis.Through.Seq;
        var window = ChangesIn(root).Since(since);
        if (window.Opaque || (compiled.HasUniqueGroups && !_source.UniquesSettled))
        {
            return false;
        }

        var dependencies = LiveDependencyAnalyzer.AnalyzeBatch([spec], _catalog.Schemas);
        if ((window.Foreign && !ForeignWritesStayInPlace(compiled, beside))
            || (window.Deletes && LiveDependencyAnalyzer.DeletesReachBack(root, dependencies.ReplicatedCollections, _catalog.Schemas, window.Foreign)))
        {
            return false;
        }

        foreach (var collection in dependencies.ReplicatedCollections)
        {
            if (!string.Equals(collection, root, StringComparison.Ordinal) && HeadOf(collection) > since)
            {
                return false;
            }
        }

        return window.Documents.Count == 0 || Untouched(spec, basis.Snapshot, compiled, window.Documents, cancellationToken);
    }

    private bool Comparable(LiveBasis basis) =>
        _schema?.Matches(basis.Schema) == true
        && basis.Through.RestoreEpoch == _watermark.RestoreEpoch
        && basis.Through.Seq <= _watermark.Seq
        && basis.Through.Seq >= _compactedThrough
        && string.Equals(basis.Through.NodeId, _watermark.NodeId, StringComparison.Ordinal);

    private bool ForeignWritesStayInPlace(CompiledCollection compiled, HashSet<string> beside)
    {
        if (compiled.HasUniqueGroups)
        {
            return false;
        }

        var fields = compiled.Schema.Fields;
        for (var i = 0; i < fields.Count; i++)
        {
            if (fields[i] is { Type: FieldType.Ref, OnDelete: OnDeleteAction.Restrict, RefCollection: { } parent }
                && (string.Equals(parent, compiled.Schema.Name, StringComparison.Ordinal)
                    || beside.Contains(parent)
                    || !_catalog.TryGetCollection(parent, out var restored)
                    || (restored.HasUniqueGroups && (_evictedBefore ??= Scalar(EvictionsSql, null) != 0))))
            {
                return false;
            }
        }

        return true;
    }

    private bool Untouched(LiveQuerySpec spec, LiveQuerySnapshot snapshot, CompiledCollection compiled, HashSet<string> changed, CancellationToken cancellationToken)
    {
        if (spec.DocumentId is { } documentId)
        {
            return !changed.Contains(documentId);
        }

        var query = spec.Query ?? new QueryRequest();
        if (spec.IncludeTotal && snapshot.Rows.Count >= Math.Min(query.Limit, _limits.MaxRowsPerQuery))
        {
            return false;
        }

        for (var i = 0; i < snapshot.Rows.Count; i++)
        {
            if (changed.Contains(snapshot.Rows[i].Id))
            {
                return false;
            }
        }

        return QueryCompiler.CompileWhere(compiled.Schema, query.Where, _catalog.Schemas, rowsKnown: true, compiled: compiled) switch
        {
            CompiledWhere where => NoneMatch(compiled, where, changed, cancellationToken),
            QueryCompileError => false,
        };
    }

    private bool NoneMatch(CompiledCollection compiled, CompiledWhere where, HashSet<string> changed, CancellationToken cancellationToken)
    {
        var opened = RawStatement.Open(
            _source.Db,
            _source.State,
            $"WITH changed(doc) AS (SELECT value FROM json_each(?1)) SELECT 1 FROM changed CROSS JOIN {compiled.QuotedTable} t0 ON t0.id = changed.doc WHERE ({where.Sql}) LIMIT 1;");
        if (opened is not RawStatement statement)
        {
            return false;
        }

        using (statement)
        {
            statement.Bind(where.Parameters);
            statement.Bind(1, JsonSerializer.Serialize(changed, EngineJson.Options));
            return !cancellationToken.IsCancellationRequested && statement.Step() == raw.SQLITE_DONE;
        }
    }

    private LiveCollectionChanges ChangesIn(string collection)
    {
        if (!_changes.TryGetValue(collection, out var changes))
        {
            changes = LiveCollectionChanges.Read(_source, collection, _oldest[collection]);
            _changes[collection] = changes;
        }

        return changes;
    }

    private long HeadOf(string collection)
    {
        if (!_heads.TryGetValue(collection, out var head))
        {
            head = Scalar(CollectionHeadSql, collection);
            _heads[collection] = head;
        }

        return head;
    }

    private static LiveSchemaState? ReadSchemaState(LiveRefreshSource source, CompiledSchemaCatalog catalog)
    {
        if (RawStatement.Open(source.Db, source.State, SchemaCatalogCache.TokenSql) is not RawStatement statement)
        {
            return null;
        }

        using (statement)
        {
            return statement.Step() == raw.SQLITE_ROW ? new LiveSchemaState(catalog, Encoding.UTF8.GetString(statement.Bytes(0))) : null;
        }
    }

    private long Scalar(string sql, string? argument)
    {
        if (RawStatement.Open(_source.Db, _source.State, sql) is not RawStatement statement)
        {
            return long.MaxValue;
        }

        using (statement)
        {
            if (argument is not null)
            {
                statement.Bind(1, argument);
            }

            return statement.Step() == raw.SQLITE_ROW ? statement.Int64(0) : long.MaxValue;
        }
    }
}
