using Microsoft.Data.Sqlite;
using TerraScale.Engine.Live;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private static readonly LiveLimits DefaultLiveLimits = new();

    private readonly union LiveWatermarkOutcome(LiveWatermark, StorageFailure);

    private readonly union PeerCursorsOutcome(IReadOnlyList<(string Peer, long Seq)>, StorageFailure);

    private readonly record struct LiveIncludes(IReadOnlyList<IncludeSpec>? Items);

    private readonly union LiveIncludesOutcome(LiveIncludes, LiveQueryError);

    public async ValueTask<LiveBatchOutcome> ExecuteLiveBatchAsync(
        string databaseKey,
        IReadOnlyDictionary<string, LiveQuerySpec> specs,
        LiveLimits? limits = null,
        Func<long, CancellationToken, ValueTask>? onWatermark = null,
        CancellationToken cancellationToken = default)
    {
        var openOutcome = await OpenExistingAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn => await RunReadAsync<LiveBatchOutcome>(
                conn,
                scope => EvaluateLiveBatchAsync(scope, specs, limits ?? DefaultLiveLimits, onWatermark, scope.Token),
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
                scope => LoadLiveDependenciesAsync(scope, specs, scope.Token),
                static failure => failure,
                cancellationToken).ConfigureAwait(false),
            DatabaseAbsent absent => absent,
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<LiveDependenciesOutcome> LoadLiveDependenciesAsync(
        ReadScope scope,
        IReadOnlyDictionary<string, LiveQuerySpec> specs,
        CancellationToken cancellationToken)
    {
        var loaded = await LoadSchemasAsync(scope.Conn, scope.Tx, cancellationToken).ConfigureAwait(false);
        return loaded switch
        {
            StorageFailure f => f,
            Dictionary<string, CollectionDefinition> schemas => LiveDependencyAnalyzer.AnalyzeBatch(specs.Values, schemas),
        };
    }

    private async ValueTask<LiveBatchOutcome> EvaluateLiveBatchAsync(
        ReadScope scope,
        IReadOnlyDictionary<string, LiveQuerySpec> specs,
        LiveLimits limits,
        Func<long, CancellationToken, ValueTask>? onWatermark,
        CancellationToken cancellationToken)
    {
        var watermark = await ReadLiveWatermarkAsync(scope, cancellationToken).ConfigureAwait(false);
        return watermark switch
        {
            LiveWatermark cut => await EvaluateAtWatermarkAsync(scope, cut, specs, limits, onWatermark, cancellationToken).ConfigureAwait(false),
            StorageFailure f => f,
        };
    }

    private async ValueTask<LiveBatchOutcome> EvaluateAtWatermarkAsync(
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
            return new LiveBatchResult(watermark, new Dictionary<string, LiveQueryItemOutcome>(StringComparer.Ordinal), new Dictionary<string, TimeSpan>(StringComparer.Ordinal));
        }

        var loaded = await LoadSchemasAsync(scope.Conn, scope.Tx, cancellationToken).ConfigureAwait(false);
        return loaded switch
        {
            StorageFailure f => f,
            Dictionary<string, CollectionDefinition> schemas => await EvaluateLiveSpecsAsync(scope, watermark, specs, limits, schemas, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<LiveWatermarkOutcome> ReadLiveWatermarkAsync(ReadScope scope, CancellationToken cancellationToken)
    {
        var stats = await ReadOpLogStatsAsync(scope.Conn, scope.Tx, cancellationToken).ConfigureAwait(false);
        return stats switch
        {
            OpLogStats s => await ReadLiveEpochAsync(scope, s.LastSeq, cancellationToken).ConfigureAwait(false),
            StorageFailure f => f,
        };
    }

    private async ValueTask<LiveWatermarkOutcome> ReadLiveEpochAsync(ReadScope scope, long seq, CancellationToken cancellationToken)
    {
        var epoch = await ReadMetaLongAsync(scope.Conn, scope.Tx, RestoreEpochMetaKey, cancellationToken).ConfigureAwait(false);
        return epoch switch
        {
            long restoreEpoch => await ReadLiveVersionVectorAsync(scope, restoreEpoch, seq, cancellationToken).ConfigureAwait(false),
            StorageFailure f => f,
        };
    }

    private async ValueTask<LiveWatermarkOutcome> ReadLiveVersionVectorAsync(ReadScope scope, long restoreEpoch, long seq, CancellationToken cancellationToken)
    {
        var cursors = await ReadLivePeerCursorsAsync(scope, cancellationToken).ConfigureAwait(false);
        return cursors switch
        {
            IReadOnlyList<(string Peer, long Seq)> peers => BuildLiveWatermark(restoreEpoch, seq, peers),
            StorageFailure f => f,
        };
    }

    private LiveWatermark BuildLiveWatermark(long restoreEpoch, long seq, IReadOnlyList<(string Peer, long Seq)> peers)
    {
        var vector = new Dictionary<string, long>(peers.Count + 1, StringComparer.Ordinal);
        for (var i = 0; i < peers.Count; i++)
        {
            vector[peers[i].Peer] = peers[i].Seq;
        }

        vector[nodeId] = seq;
        return new LiveWatermark(restoreEpoch, nodeId, seq, vector);
    }

    private static async ValueTask<PeerCursorsOutcome> ReadLivePeerCursorsAsync(ReadScope scope, CancellationToken cancellationToken)
    {
        var rows = await SqliteAdapter.QueryAsync(
            scope.Conn,
            scope.Tx,
            "SELECT peer_node, last_seq FROM _ts_peer_cursors ORDER BY peer_node ASC;",
            [],
            static reader => (Peer: reader.GetString(0), Seq: reader.GetInt64(1)),
            cancellationToken).ConfigureAwait(false);
        return rows switch
        {
            IReadOnlyList<(string Peer, long Seq)> peers => (PeerCursorsOutcome)peers,
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<LiveBatchResult> EvaluateLiveSpecsAsync(
        ReadScope scope,
        LiveWatermark watermark,
        IReadOnlyDictionary<string, LiveQuerySpec> specs,
        LiveLimits limits,
        Dictionary<string, CollectionDefinition> schemas,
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
                ? await EvaluateLiveSpecWithinAsync(scope, spec, limits, schemas, budget, cancellationToken).ConfigureAwait(false)
                : await EvaluateLiveSpecAsync(scope, spec, limits, schemas, cancellationToken).ConfigureAwait(false);
            costs[key] = timeProvider.GetElapsedTime(begun);
        }

        return new LiveBatchResult(watermark, results, costs);
    }

    private async ValueTask<LiveQueryItemOutcome> EvaluateLiveSpecWithinAsync(
        ReadScope scope,
        LiveQuerySpec spec,
        LiveLimits limits,
        Dictionary<string, CollectionDefinition> schemas,
        TimeSpan budget,
        CancellationToken cancellationToken)
    {
        return await WithinDeadlineAsync(
            scope.Conn,
            budget,
            token => EvaluateLiveSpecAsync(scope with { Token = token }, spec, limits, schemas, token),
            static elapsed => (LiveQueryItemOutcome)LiveBudgetExceeded(elapsed),
            cancellationToken).ConfigureAwait(false);
    }

    private static LiveQueryError LiveBudgetExceeded(TimeSpan budget) =>
        new(LiveErrorCodes.LimitExceeded, $"Live query evaluation exceeded its {(long)budget.TotalMilliseconds} ms budget; it is retried with backoff. Narrow the filter, lower the limit or index the sorted and filtered fields.", Retryable: true);

    private static async ValueTask<LiveQueryItemOutcome> EvaluateLiveSpecAsync(
        ReadScope scope,
        LiveQuerySpec? spec,
        LiveLimits limits,
        Dictionary<string, CollectionDefinition> schemas,
        CancellationToken cancellationToken)
    {
        if (spec is null || string.IsNullOrWhiteSpace(spec.Collection))
        {
            return LiveError(LiveErrorCodes.InvalidSpec, "Live query spec requires a collection.");
        }

        var modes = (spec.DocumentId is null ? 0 : 1) + (spec.Aggregate is null ? 0 : 1) + (spec.Search is null ? 0 : 1) + (spec.Query is null ? 0 : 1);
        if (modes > 1)
        {
            return LiveError(LiveErrorCodes.InvalidSpec, "Live query spec may set only one of documentId, aggregate, search or query.");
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
            ? await EvaluateLiveSearchAsync(scope, spec, search, limits, schemas, cancellationToken).ConfigureAwait(false)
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
            return LiveError(LiveErrorCodes.InvalidQuery, "Invalid document id.");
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

    private static async ValueTask<LiveQueryItemOutcome> EvaluateLiveAggregateAsync(
        ReadScope scope,
        string collection,
        AggregateRequest aggregate,
        LiveLimits limits,
        Dictionary<string, CollectionDefinition> schemas,
        CancellationToken cancellationToken)
    {
        var outcome = await ExecuteAggregateAsync(scope, collection, aggregate, schemas, cancellationToken).ConfigureAwait(false);
        return outcome switch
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
    }

    private static async ValueTask<LiveQueryItemOutcome> EvaluateLiveSearchAsync(
        ReadScope scope,
        LiveQuerySpec spec,
        SearchRequest search,
        LiveLimits limits,
        Dictionary<string, CollectionDefinition> schemas,
        CancellationToken cancellationToken)
    {
        if (search.Offset > 0)
        {
            return LiveError(LiveErrorCodes.InvalidQuery, "Live search does not support offset pagination.");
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

        var outcome = await ExecuteSearchAsync(scope, spec.Collection, request, fts.Expression, schemas, cancellationToken).ConfigureAwait(false);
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
    };

    private static LiveQueryError LiveValidationFailure(EngineValidationFailure failure) => failure.Kind switch
    {
        InvalidRequest => LiveError(LiveErrorCodes.InvalidQuery, failure.Message),
        ResponseBudgetExceeded => new(LiveErrorCodes.LimitExceeded, $"{failure.Message} This live query is retried with backoff.", Retryable: true),
    };

    private static LiveQueryError LiveError(string code, string message) =>
        new(code, message, Retryable: false);
}
