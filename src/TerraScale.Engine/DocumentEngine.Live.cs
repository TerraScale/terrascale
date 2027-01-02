using System.Globalization;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Engine.Live;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const string LiveWatermarkPositionalSql = """
        SELECT 0, '', COALESCE(MAX(seq), 0), '' FROM _ts_oplog
        UNION ALL
        SELECT 1, '', 0, value FROM _ts_meta WHERE key = ?1
        UNION ALL
        SELECT 2, peer_node, last_seq, '' FROM _ts_peer_cursors;
        """;

    private static readonly LiveLimits DefaultLiveLimits = new();

    private readonly union LiveWatermarkOutcome(LiveWatermark, StorageFailure);

    private readonly record struct LiveIncludes(IReadOnlyList<IncludeSpec>? Items);

    private readonly union LiveIncludesOutcome(LiveIncludes, LiveQueryError);

    public async ValueTask<LiveBatchOutcome> ExecuteLiveBatchAsync(
        string databaseKey,
        IReadOnlyDictionary<string, LiveQuerySpec> specs,
        LiveLimits? limits = null,
        Func<long, CancellationToken, ValueTask>? onWatermark = null,
        CancellationToken cancellationToken = default)
    {
        if (specs.Count > 0 && await EnsureLiveSearchFtsAsync(databaseKey, specs, cancellationToken).ConfigureAwait(false) is { } ftsFailure)
        {
            return ftsFailure;
        }

        var openOutcome = await OpenExistingAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn => await RunReadAsync<LiveBatchOutcome>(
                conn,
                scope => EvaluateLiveBatchAsync(databaseKey, scope, specs, limits ?? DefaultLiveLimits, onWatermark, scope.Token),
                static failure => failure,
                cancellationToken).ConfigureAwait(false),
            DatabaseAbsent absent => absent,
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public async ValueTask<LiveDependenciesOutcome> ResolveLiveDependenciesAsync(
        string databaseKey,
        IReadOnlyDictionary<string, LiveQuerySpec> specs,
        CancellationToken cancellationToken = default)
    {
        var openOutcome = await OpenExistingAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn => await RunReadAsync<LiveDependenciesOutcome>(
                conn,
                scope => LoadLiveDependenciesAsync(databaseKey, scope, specs, scope.Token),
                static failure => failure,
                cancellationToken).ConfigureAwait(false),
            DatabaseAbsent absent => absent,
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<LiveDependenciesOutcome> LoadLiveDependenciesAsync(
        string databaseKey,
        ReadScope scope,
        IReadOnlyDictionary<string, LiveQuerySpec> specs,
        CancellationToken cancellationToken)
    {
        var loaded = await LoadCatalogAsync(databaseKey, scope.Conn, scope.Tx, cancellationToken).ConfigureAwait(false);
        return loaded switch
        {
            StorageFailure f => f,
            CompiledSchemaCatalog catalog => LiveDependencyAnalyzer.AnalyzeBatch(specs.Values, catalog.Schemas),
        };
    }

    private async ValueTask<LiveBatchOutcome> EvaluateLiveBatchAsync(
        string databaseKey,
        ReadScope scope,
        IReadOnlyDictionary<string, LiveQuerySpec> specs,
        LiveLimits limits,
        Func<long, CancellationToken, ValueTask>? onWatermark,
        CancellationToken cancellationToken)
    {
        var source = CatalogSource.Of(_hot.Peek(databaseKey));
        var watermark = ReadLiveWatermark(scope, cancellationToken);
        return watermark switch
        {
            LiveWatermark cut => await EvaluateAtWatermarkAsync(source, scope, cut, specs, limits, onWatermark, cancellationToken).ConfigureAwait(false),
            StorageFailure f => f,
        };
    }

    private async ValueTask<LiveBatchOutcome> EvaluateAtWatermarkAsync(
        CatalogSource source,
        ReadScope scope,
        LiveWatermark watermark,
        IReadOnlyDictionary<string, LiveQuerySpec> specs,
        LiveLimits limits,
        Func<long, CancellationToken, ValueTask>? onWatermark,
        CancellationToken cancellationToken)
    {
        if (onWatermark is not null)
        {
            await onWatermark(watermark.Seq, cancellationToken).ConfigureAwait(false);
        }

        if (specs.Count == 0)
        {
            return EmptyLiveBatch(watermark);
        }

        var loaded = await LoadCatalogOfSnapshotAsync(source, scope.Conn, scope.Tx, cancellationToken).ConfigureAwait(false);
        return loaded switch
        {
            StorageFailure f => f,
            CompiledSchemaCatalog catalog => await EvaluateLiveSpecsAsync(scope, watermark, specs, limits, catalog, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<StorageFailure?> EnsureLiveSearchFtsAsync(
        string databaseKey,
        IReadOnlyDictionary<string, LiveQuerySpec> specs,
        CancellationToken cancellationToken)
    {
        HashSet<string>? searchCollections = null;
        foreach (var spec in specs.Values)
        {
            if (spec?.Search is not null && !string.IsNullOrWhiteSpace(spec.Collection))
            {
                searchCollections ??= new HashSet<string>(StringComparer.Ordinal);
                searchCollections.Add(spec.Collection);
            }
        }

        if (searchCollections is null)
        {
            return null;
        }

        var cached = _hot.Peek(databaseKey)?.Catalog;
        foreach (var collection in searchCollections)
        {
            if (cached is not null && cached.TryGetCollection(collection, out var existing) && (!existing.CanSearch || existing.HasFtsTable))
            {
                continue;
            }

            var ensured = await EnsureFtsTableMaterializedAsync(databaseKey, collection, cancellationToken).ConfigureAwait(false);
            switch (ensured)
            {
                case FtsMaterialized:
                case CollectionNotFound:
                    break;
                case StorageFailure failure:
                    return failure;
            }
        }

        return null;
    }

    private LiveWatermarkOutcome ReadLiveWatermark(ReadScope scope, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var db = SqliteRaw.GetHandle(scope.Conn);
        if (SqliteRaw.RentStatement(db, LiveWatermarkPositionalSql, out var lease) is { } prepErr)
        {
            return MapLiveReadFailure(prepErr);
        }

        var healthy = false;
        try
        {
            var stmt = lease.Stmt!;
            raw.sqlite3_bind_text(stmt, 1, RestoreEpochMetaKey);
            long seq = 0;
            long restoreEpoch = 0;
            var vector = new Dictionary<string, long>(4, StringComparer.Ordinal);
            while (true)
            {
                var rc = raw.sqlite3_step(stmt);
                if (rc == raw.SQLITE_ROW)
                {
                    var kind = raw.sqlite3_column_int(stmt, 0);
                    if (kind == 0)
                    {
                        seq = raw.sqlite3_column_int64(stmt, 2);
                    }
                    else if (kind == 1)
                    {
                        var text = raw.sqlite3_column_text(stmt, 3).utf8_to_string();
                        if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out restoreEpoch))
                        {
                            healthy = true;
                            return new StorageFailure($"Meta value '{RestoreEpochMetaKey}' is not an integer.");
                        }
                    }
                    else
                    {
                        vector[raw.sqlite3_column_text(stmt, 1).utf8_to_string()] = raw.sqlite3_column_int64(stmt, 2);
                    }

                    continue;
                }

                if (rc == raw.SQLITE_DONE)
                {
                    healthy = true;
                    vector[nodeId] = seq;
                    return new LiveWatermark(restoreEpoch, nodeId, seq, vector);
                }

                return MapLiveReadFailure(SqliteRaw.MapError(db, rc));
            }
        }
        finally
        {
            lease.Return(healthy);
        }
    }

    private static StorageFailure MapLiveReadFailure(SqliteWriteOutcome error) => error switch
    {
        SqliteBusy b => StorageFailure.Busy(b.Detail),
        SqliteStorageFailure f => new StorageFailure(f.Detail),
        SqliteUniqueViolation u => new StorageFailure(u.Detail),
        SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
        SqliteConstraintViolation c => new StorageFailure(c.Detail),
        int => new StorageFailure("Unexpected SQLite read result."),
    };

    private async ValueTask<LiveBatchResult> EvaluateLiveSpecsAsync(
        ReadScope scope,
        LiveWatermark watermark,
        IReadOnlyDictionary<string, LiveQuerySpec> specs,
        LiveLimits limits,
        CompiledSchemaCatalog catalog,
        CancellationToken cancellationToken)
    {
        var results = new Dictionary<string, LiveQueryItemOutcome>(specs.Count, StringComparer.Ordinal);
        var costs = new Dictionary<string, TimeSpan>(specs.Count, StringComparer.Ordinal);
        var started = timeProvider.GetTimestamp();
        foreach (var (key, spec) in specs)
        {
            if (limits.TickSlice is { } slice && results.Count > 0 && timeProvider.GetElapsedTime(started) >= slice)
            {
                break;
            }

            var begun = timeProvider.GetTimestamp();
            results[key] = limits.QueryBudget is { } budget
                ? await EvaluateLiveSpecWithinAsync(scope, spec, limits, catalog, budget, cancellationToken).ConfigureAwait(false)
                : await EvaluateLiveSpecAsync(scope, spec, limits, catalog, cancellationToken).ConfigureAwait(false);
            costs[key] = timeProvider.GetElapsedTime(begun);
        }

        return new LiveBatchResult(watermark, results, costs, costs);
    }

    private async ValueTask<LiveQueryItemOutcome> EvaluateLiveSpecWithinAsync(
        ReadScope scope,
        LiveQuerySpec spec,
        LiveLimits limits,
        CompiledSchemaCatalog catalog,
        TimeSpan budget,
        CancellationToken cancellationToken)
    {
        return await WithinDeadlineAsync(
            scope.Conn,
            budget,
            token => EvaluateLiveSpecAsync(scope with { Token = token }, spec, limits, catalog, token),
            static elapsed => (LiveQueryItemOutcome)LiveBudgetExceeded(elapsed),
            cancellationToken).ConfigureAwait(false);
    }

    private static LiveQueryError LiveBudgetExceeded(TimeSpan budget) =>
        new(LiveErrorCodes.LimitExceeded, $"Live query evaluation exceeded its {(long)budget.TotalMilliseconds} ms budget; it is retried with backoff. Narrow the filter, lower the limit or index the sorted and filtered fields.", Retryable: true);

    private static async ValueTask<LiveQueryItemOutcome> EvaluateLiveSpecAsync(
        ReadScope scope,
        LiveQuerySpec? spec,
        LiveLimits limits,
        CompiledSchemaCatalog catalog,
        CancellationToken cancellationToken)
    {
        var schemas = catalog.Schemas;
        if (spec is null || string.IsNullOrWhiteSpace(spec.Collection))
        {
            return LiveError(LiveErrorCodes.InvalidSpec, "Live query spec requires a collection.");
        }

        var modes = (spec.DocumentId is null ? 0 : 1) + (spec.Aggregate is null ? 0 : 1) + (spec.Search is null ? 0 : 1) + (spec.Query is null ? 0 : 1);
        if (modes > 1)
        {
            return LiveError(LiveErrorCodes.InvalidSpec, "Live query spec may set only one of documentId, aggregate, search or query.");
        }

        if (SelectEntries.HasComputed(spec.Query?.Select) || SelectEntries.HasComputed(spec.Select))
        {
            return LiveError(LiveErrorCodes.InvalidQuery, "Computed select entries are not available in live queries yet; select stored fields and compute on the client.");
        }

        if (ExpressionClasses.UsesClock(spec.Query) || ExpressionClasses.UsesClock(spec.Aggregate)
            || ExpressionClasses.UsesClock(spec.Search?.Where) || ExpressionClasses.UsesClock(spec.Include))
        {
            return LiveError(LiveErrorCodes.ClockExpression, "A live query cannot use Now, because its answer would change without any write. Pass the time as a value instead, for example {\"value\":\"2026-01-01T00:00:00Z\",\"type\":\"DateTime\"}.");
        }

        if (spec.DocumentId is { } documentId)
        {
            return await EvaluateLiveDocumentAsync(scope, spec, documentId, limits, schemas, cancellationToken).ConfigureAwait(false);
        }

        if (spec.Aggregate is { } aggregate)
        {
            return await EvaluateLiveAggregateAsync(scope, spec.Collection, aggregate, limits, schemas, cancellationToken).ConfigureAwait(false);
        }

        return spec.Search is { } search
            ? await EvaluateLiveSearchAsync(scope, spec, search, limits, catalog, cancellationToken).ConfigureAwait(false)
            : await EvaluateLiveQueryAsync(scope, spec, spec.Query ?? new QueryRequest(), limits, schemas, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<LiveQueryItemOutcome> EvaluateLiveDocumentAsync(
        ReadScope scope,
        LiveQuerySpec spec,
        string documentId,
        LiveLimits limits,
        Dictionary<string, CollectionDefinition> schemas,
        CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(documentId))
        {
            return LiveError(LiveErrorCodes.InvalidQuery, Identifiers.InvalidDocumentIdMessage);
        }

        var capped = CapLiveIncludes(spec.Include, limits, 0);
        if (capped is LiveQueryError includeError)
        {
            return includeError;
        }

        var include = capped is LiveIncludes includes ? includes.Items : null;
        if ((ValidateSelect(spec.Select) ?? ValidateIncludes(include)) is { } invalid)
        {
            return LiveError(LiveErrorCodes.InvalidQuery, invalid);
        }

        var fetched = await ExecuteGetDocumentAsync(scope, spec.Collection, documentId, include, schemas, cancellationToken).ConfigureAwait(false);
        return ToLiveDocument(ProjectSingle(fetched, spec.Select, include));
    }

    private static ValueTask<LiveQueryItemOutcome> EvaluateLiveAggregateAsync(
        ReadScope scope,
        string collection,
        AggregateRequest aggregate,
        LiveLimits limits,
        Dictionary<string, CollectionDefinition> schemas,
        CancellationToken cancellationToken)
    {
        var outcome = ExecuteAggregateSync(scope, collection, aggregate, schemas, cancellationToken);
        LiveQueryItemOutcome result = outcome switch
        {
            AggregateResponse response when response.Rows.Count > limits.MaxAggregateRows => new LiveQueryError(
                LiveErrorCodes.LimitExceeded,
                $"Live aggregate produces more than {limits.MaxAggregateRows} rows; it is retried with backoff. Narrow the filter or group by fewer fields.",
                Retryable: true),
            AggregateResponse response => new LiveQuerySnapshot(LiveCanonical.AggregateDigest(response.Rows), [], null, response.Rows),
            CollectionNotFound nf => LiveCollectionMissing(nf),
            EngineValidationFailure v => LiveValidationFailure(v),
            StorageFailure f => LiveStorageFailure(f),
        };
        return ValueTask.FromResult(result);
    }

    private static async ValueTask<LiveQueryItemOutcome> EvaluateLiveSearchAsync(
        ReadScope scope,
        LiveQuerySpec spec,
        SearchRequest search,
        LiveLimits limits,
        CompiledSchemaCatalog catalog,
        CancellationToken cancellationToken)
    {
        if (search.Offset > 0)
        {
            return LiveError(LiveErrorCodes.InvalidQuery, "Live search does not support offset pagination.");
        }
        if (search.Scores || search.IdsOnly || search.Vector is not null)
        {
            return LiveError(LiveErrorCodes.InvalidQuery, "Live search does not support scores, idsOnly or vector. match and languages work.");
        }

        var capped = CapLiveIncludes(search.Include ?? spec.Include, limits, 0);
        if (capped is LiveQueryError includeError)
        {
            return includeError;
        }

        var request = search with
        {
            Limit = Math.Min(search.Limit, limits.MaxRowsPerQuery),
            Offset = 0,
            IncludeTotal = spec.IncludeTotal,
            Include = capped is LiveIncludes includes ? includes.Items : null,
            Select = search.Select ?? spec.Select,
        };
        if (ValidateSearchRequest(spec.Collection, request) is { } invalid)
        {
            return LiveError(LiveErrorCodes.InvalidQuery, invalid);
        }

        var fts = BuildSafeFtsQuery(request.Query);
        if (fts.Tokens > QueryLimits.MaxSearchTokens)
        {
            return LiveError(LiveErrorCodes.InvalidQuery, SearchTokensExceededMessage);
        }

        var outcome = await ExecuteSearchCatalogAsync(scope, spec.Collection, request, fts.Expression, catalog, vectorHits: null, cancellationToken).ConfigureAwait(false);
        return ToLiveRows(outcome, spec.IncludeTotal);
    }

    private static async ValueTask<LiveQueryItemOutcome> EvaluateLiveQueryAsync(
        ReadScope scope,
        LiveQuerySpec spec,
        QueryRequest query,
        LiveLimits limits,
        Dictionary<string, CollectionDefinition> schemas,
        CancellationToken cancellationToken)
    {
        if (query.Offset > 0)
        {
            return LiveError(LiveErrorCodes.InvalidQuery, "Live queries do not support offset pagination.");
        }
        if (query.Cursor is not null)
        {
            return LiveError(LiveErrorCodes.InvalidQuery, "Live queries do not support cursor pagination.");
        }

        var capped = CapLiveIncludes(query.Include ?? spec.Include, limits, 0);
        if (capped is LiveQueryError includeError)
        {
            return includeError;
        }

        var request = query with
        {
            Limit = Math.Min(query.Limit, limits.MaxRowsPerQuery),
            Offset = 0,
            Cursor = null,
            IncludeTotal = spec.IncludeTotal,
            Include = capped is LiveIncludes includes ? includes.Items : null,
            Select = query.Select ?? spec.Select,
        };
        if (ValidateQueryRequest(spec.Collection, request) is { } invalid)
        {
            return LiveError(LiveErrorCodes.InvalidQuery, invalid);
        }

        var outcome = await ExecuteQueryAsync(scope, spec.Collection, request, schemas, cancellationToken).ConfigureAwait(false);
        return ToLiveRows(outcome, spec.IncludeTotal);
    }

    private static LiveIncludesOutcome CapLiveIncludes(IReadOnlyList<IncludeSpec>? includes, LiveLimits limits, int depth)
    {
        if (includes is null || includes.Count == 0)
        {
            return new LiveIncludes(includes);
        }
        if (depth >= limits.MaxIncludeDepth)
        {
            return LiveError(LiveErrorCodes.LimitExceeded, $"Live include nesting depth exceeds the limit of {limits.MaxIncludeDepth}.");
        }

        var capped = new IncludeSpec[includes.Count];
        for (var i = 0; i < includes.Count; i++)
        {
            if (includes[i] is not { } include)
            {
                return LiveError(LiveErrorCodes.InvalidQuery, $"Include entry {i} must name a relation.");
            }

            var nested = CapLiveIncludes(include.Include, limits, depth + 1);
            if (nested is LiveQueryError nestedError)
            {
                return nestedError;
            }

            capped[i] = include with
            {
                Limit = include.Limit is int limit and > 0 ? Math.Min(limit, limits.MaxIncludePerParent) : limits.MaxIncludePerParent,
                Include = nested is LiveIncludes inner ? inner.Items : null,
            };
        }

        return new LiveIncludes(capped);
    }

    private static LiveQueryItemOutcome ToLiveDocument(GetDocumentOutcome outcome) => outcome switch
    {
        StoredDocument doc => BuildLiveSnapshot([doc], null),
        DocumentNotFound => BuildLiveSnapshot([], null),
        CollectionNotFound nf => LiveCollectionMissing(nf),
        EngineValidationFailure v => LiveValidationFailure(v),
        StorageFailure f => LiveStorageFailure(f),
    };

    private static LiveQueryItemOutcome ToLiveRows(QueryDocumentsOutcome outcome, bool includeTotal) => outcome switch
    {
        QueryResponse response => BuildLiveSnapshot(response.Items, includeTotal ? response.Total : null),
        CollectionNotFound nf => LiveCollectionMissing(nf),
        EngineValidationFailure v => LiveValidationFailure(v),
        StorageFailure f => LiveStorageFailure(f),
    };

    private static LiveQuerySnapshot BuildLiveSnapshot(IReadOnlyList<StoredDocument> items, long? total)
    {
        var rows = new LiveRowSnapshot[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            rows[i] = LiveCanonical.ToLiveRow(items[i]);
        }

        return new LiveQuerySnapshot(LiveCanonical.QueryDigest(total, rows), rows, total);
    }

    private static LiveQueryError LiveCollectionMissing(CollectionNotFound missing) =>
        LiveError(LiveErrorCodes.CollectionNotFound, $"Collection '{missing.Name}' does not exist.");

    public static LiveQueryError LiveStorageFailure(StorageFailure failure) => failure.Kind switch
    {
        StorageFault => new(LiveErrorCodes.StorageFailure, "A storage error stopped this live query; it is retried with backoff.", Retryable: true),
        StorageTimedOut timedOut => LiveBudgetExceeded(timedOut.Budget),
        StorageContended => new(LiveErrorCodes.StorageFailure, "The database is busy; this live query is retried with backoff.", Retryable: true),
        StorageWriteTimedOut timedOut => LiveBudgetExceeded(timedOut.Budget),
        StorageTransactionTimedOut timedOut => LiveBudgetExceeded(timedOut.Budget),
        StorageNodeRetiring => new(LiveErrorCodes.StorageFailure, "This node is retiring; this live query is retried with backoff.", Retryable: true),
        StorageStrongUnavailable or StorageStrongUndecided => new(LiveErrorCodes.StorageFailure, "The strongly consistent database has no reachable owner; this live query is retried with backoff.", Retryable: true),
    };

    private static LiveQueryError LiveValidationFailure(EngineValidationFailure failure) => failure.Kind switch
    {
        InvalidRequest => LiveError(LiveErrorCodes.InvalidQuery, failure.Message),
        ResponseBudgetExceeded => new(LiveErrorCodes.LimitExceeded, $"{failure.Message} This live query is retried with backoff.", Retryable: true),
        ExpressionOverflow => LiveError(LiveErrorCodes.InvalidQuery, failure.Message),
    };

    private static LiveQueryError LiveError(string code, string message) =>
        new(code, message, Retryable: false);
}
