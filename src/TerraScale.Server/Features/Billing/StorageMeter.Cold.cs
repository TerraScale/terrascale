using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Storage;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public sealed partial class StorageMeter
{
    private const int ColdVerifyBatchSize = 128;

    private readonly record struct ProjectColdNode(string NodeId, long Count, long RawCount);

    private readonly union ColdScanOutcome(Dictionary<string, long>, BillingStorageError);

    private readonly union BatchVerifyOutcome(long, BillingStorageError);

    private readonly record struct BatchNeedsQuery;

    private readonly union BatchFastCheckOutcome(long, BatchNeedsQuery, BillingStorageError);

    private readonly record struct StreamedNodeCold(long VerifiedBytes, long RowsSeen);

    private readonly union StreamedNodeColdOutcome(StreamedNodeCold, BillingStorageError);

    private readonly record struct CollectedNodeCold(long RowsSeen);

    private readonly union CollectedNodeColdOutcome(CollectedNodeCold, BillingStorageError);

    private async ValueTask<ColdSummaryOutcome> MeasureColdDatabasesAsync(
        string[] chunk,
        (string Region, bool Primary)? region,
        string regionKey,
        CancellationToken cancellationToken)
    {
        var summary = new Dictionary<string, CachedProjectCold>(chunk.Length, StringComparer.Ordinal);
        List<string>? missing = null;
        for (var i = 0; i < chunk.Length; i++)
        {
            var id = chunk[i];
            if (_projectCold.TryGet(id, regionKey, out var cached))
            {
                summary[id] = cached;
            }
            else
            {
                (missing ??= []).Add(id);
            }
        }

        if (missing is null)
        {
            return summary;
        }

        var ticket = _projectCold.BeginLoad(missing);
        var completed = false;
        try
        {
            var agg = await _engine.AggregateAsync(
                Db,
                TieredStorageStore.Collection,
                new AggregateRequest(
                    Where: new FilterNode(FilterOperator.And, Children: [ProjectFilter(missing), Eq("tier", StorageTier.Cold)]),
                    GroupBy: ["project_id", "node_id"],
                    Metrics:
                    [
                        new AggregateMetric("count", AggregateFunction.Count),
                        new AggregateMetric("raw_count", AggregateFunction.Count, "raw_bytes"),
                    ]),
                cancellationToken);
            RowsOutcome aggRows = agg switch
            {
                AggregateResponse r => r.Rows.ToArray(),
                CollectionNotFound => Array.Empty<IReadOnlyDictionary<string, JsonElement>>(),
                EngineValidationFailure v => new BillingStorageError(v.Message),
                StorageFailure s => new BillingStorageError(s.Detail),
            };
            var outcome = aggRows switch
            {
                IReadOnlyDictionary<string, JsonElement>[] foundRows => await ResolveMissingColdAsync(missing, foundRows, summary, region, cancellationToken),
                BillingStorageError failure => failure,
            };
            if (outcome is Dictionary<string, CachedProjectCold> resolved)
            {
                _projectCold.CompleteLoad(ticket, regionKey, resolved);
                completed = true;
            }

            return outcome;
        }
        finally
        {
            if (!completed)
            {
                _projectCold.AbortLoad(ticket);
            }
        }
    }

    private async ValueTask<ColdSummaryOutcome> ResolveMissingColdAsync(
        List<string> missing,
        IReadOnlyDictionary<string, JsonElement>[] rows,
        Dictionary<string, CachedProjectCold> summary,
        (string Region, bool Primary)? region,
        CancellationToken cancellationToken)
    {
        var nodesByProject = new Dictionary<string, List<ProjectColdNode>>(StringComparer.Ordinal);
        for (var i = 0; i < rows.Length; i++)
        {
            var count = OptionalLong(rows[i], "count") ?? 0L;
            if (count > 0
                && OptionalString(rows[i], "project_id") is { } projectId
                && OptionalString(rows[i], "node_id") is { } nodeId)
            {
                if (!nodesByProject.TryGetValue(projectId, out var list))
                {
                    list = [];
                    nodesByProject[projectId] = list;
                }

                list.Add(new ProjectColdNode(nodeId, count, OptionalLong(rows[i], "raw_count") ?? 0L));
            }
        }

        for (var i = 0; i < missing.Count; i++)
        {
            var projectId = missing[i];
            if (!nodesByProject.TryGetValue(projectId, out var nodes) || nodes.Count == 0)
            {
                summary[projectId] = new CachedProjectCold(0, []);
                continue;
            }

            var measured = await MeasureSingleProjectColdAsync(projectId, nodes, region, cancellationToken);
            long totalBytes;
            var error = measured switch
            {
                long bytes => SetLong(out totalBytes, bytes),
                BillingStorageError failure => SetError(out totalBytes, failure),
            };
            if (error is { } failed)
            {
                return failed;
            }

            var nodeIds = new string[nodes.Count];
            for (var n = 0; n < nodes.Count; n++)
            {
                nodeIds[n] = nodes[n].NodeId;
            }

            summary[projectId] = new CachedProjectCold(totalBytes, nodeIds);
        }

        return summary;
    }

    private async ValueTask<BatchVerifyOutcome> MeasureSingleProjectColdAsync(
        string projectId,
        List<ProjectColdNode> nodes,
        (string Region, bool Primary)? region,
        CancellationToken cancellationToken)
    {
        if (!PlatformIdentity.IsPlatformProject(projectId))
        {
            if (nodes.Count == 1)
            {
                var single = nodes[0];
                var streamed = await StreamSingleNodeColdAsync(projectId, single, region, cancellationToken);
                return streamed switch
                {
                    StreamedNodeCold done when done.RowsSeen == single.Count => done.VerifiedBytes,
                    StreamedNodeCold => await MeasureProjectColdByIdScanAsync(projectId, region, cancellationToken),
                    BillingStorageError failure => failure,
                };
            }

            var merged = new Dictionary<string, long>(StringComparer.Ordinal);
            var matchedAll = true;
            for (var n = 0; n < nodes.Count; n++)
            {
                var collected = await CollectNodeColdByStateKeyAsync(projectId, nodes[n], merged, cancellationToken);
                var collectError = collected switch
                {
                    CollectedNodeCold done when done.RowsSeen == nodes[n].Count => (BillingStorageError?)null,
                    CollectedNodeCold => MarkIncomplete(out matchedAll),
                    BillingStorageError failure => failure,
                };
                if (collectError is { } failed)
                {
                    return failed;
                }

                if (!matchedAll)
                {
                    break;
                }
            }

            if (matchedAll)
            {
                return merged.Count > 0
                    ? await VerifyProjectColdBytesAsync(projectId, merged, region, cancellationToken)
                    : 0L;
            }
        }

        return await MeasureProjectColdByIdScanAsync(projectId, region, cancellationToken);
    }

    private static BillingStorageError? MarkIncomplete(out bool matchedAll)
    {
        matchedAll = false;
        return null;
    }

    private async ValueTask<StreamedNodeColdOutcome> StreamSingleNodeColdAsync(
        string projectId,
        ProjectColdNode node,
        (string Region, bool Primary)? region,
        CancellationToken cancellationToken)
    {
        var prefix = $"{node.NodeId}:{SystemStore.ProjectDbKey(projectId, string.Empty)}";
        var upper = $"{prefix[..^1]}`";
        var select = ColdSelectFields(node);
        var pageEntries = new Dictionary<string, long>(PageSize, StringComparer.Ordinal);
        string? lastStateKey = null;
        var verifiedTotal = 0L;
        var rowsSeen = 0L;

        while (true)
        {
            var filter = BuildStateKeyRangeFilter(projectId, prefix, upper, lastStateKey);
            var page = await _engine.QueryAsync(
                Db,
                TieredStorageStore.Collection,
                new QueryRequest(
                    Where: filter,
                    Sort: [new SortSpec("state_key")],
                    Select: select,
                    Limit: PageSize,
                    IncludeTotal: false),
                cancellationToken);
            IReadOnlyList<StoredDocument>? items = null;
            var pageError = page switch
            {
                QueryResponse response => SetItems(out items, response.Items),
                CollectionNotFound => SetEmptyItems(out items),
                EngineValidationFailure v => new BillingStorageError(v.Message),
                StorageFailure s => new BillingStorageError(s.Detail),
            };
            if (pageError is { } failedPage)
            {
                return failedPage;
            }

            if (items!.Count == 0)
            {
                return new StreamedNodeCold(verifiedTotal, rowsSeen);
            }

            rowsSeen += items.Count;
            pageEntries.Clear();
            string? nextLastStateKey = null;
            for (var i = 0; i < items.Count; i++)
            {
                var state = items[i];
                var stateKey = SystemDocuments.ReadRequiredString(state, "state_key");
                nextLastStateKey = stateKey;
                var bytes = ReadColdRowBytes(state.Data);
                if (bytes <= 0)
                {
                    continue;
                }

                var name = OptionalString(state.Data, "database_name")
                    ?? (stateKey.Length > prefix.Length ? stateKey[prefix.Length..] : null);
                if (string.IsNullOrEmpty(name))
                {
                    continue;
                }

                if (!pageEntries.TryGetValue(name, out var existing) || bytes > existing)
                {
                    pageEntries[name] = bytes;
                }
            }

            if (pageEntries.Count > 0)
            {
                var verified = await VerifyProjectColdBytesAsync(projectId, pageEntries, region, cancellationToken);
                var verifyError = verified switch
                {
                    long delta => AddLong(ref verifiedTotal, delta),
                    BillingStorageError failure => failure,
                };
                if (verifyError is { } failedVerify)
                {
                    return failedVerify;
                }
            }

            if (items.Count < PageSize || nextLastStateKey is null)
            {
                return new StreamedNodeCold(verifiedTotal, rowsSeen);
            }

            lastStateKey = nextLastStateKey;
        }
    }

    private async ValueTask<CollectedNodeColdOutcome> CollectNodeColdByStateKeyAsync(
        string projectId,
        ProjectColdNode node,
        Dictionary<string, long> merged,
        CancellationToken cancellationToken)
    {
        var prefix = $"{node.NodeId}:{SystemStore.ProjectDbKey(projectId, string.Empty)}";
        var upper = $"{prefix[..^1]}`";
        var select = ColdSelectFields(node);
        string? lastStateKey = null;
        var rowsSeen = 0L;

        while (true)
        {
            var filter = BuildStateKeyRangeFilter(projectId, prefix, upper, lastStateKey);
            var page = await _engine.QueryAsync(
                Db,
                TieredStorageStore.Collection,
                new QueryRequest(
                    Where: filter,
                    Sort: [new SortSpec("state_key")],
                    Select: select,
                    Limit: PageSize,
                    IncludeTotal: false),
                cancellationToken);
            IReadOnlyList<StoredDocument>? items = null;
            var pageError = page switch
            {
                QueryResponse response => SetItems(out items, response.Items),
                CollectionNotFound => SetEmptyItems(out items),
                EngineValidationFailure v => new BillingStorageError(v.Message),
                StorageFailure s => new BillingStorageError(s.Detail),
            };
            if (pageError is { } failedPage)
            {
                return failedPage;
            }

            if (items!.Count == 0)
            {
                return new CollectedNodeCold(rowsSeen);
            }

            rowsSeen += items.Count;
            string? nextLastStateKey = null;
            for (var i = 0; i < items.Count; i++)
            {
                var state = items[i];
                var stateKey = SystemDocuments.ReadRequiredString(state, "state_key");
                nextLastStateKey = stateKey;
                var bytes = ReadColdRowBytes(state.Data);
                if (bytes <= 0)
                {
                    continue;
                }

                var name = OptionalString(state.Data, "database_name")
                    ?? (stateKey.Length > prefix.Length ? stateKey[prefix.Length..] : null);
                if (string.IsNullOrEmpty(name))
                {
                    continue;
                }

                if (!merged.TryGetValue(name, out var existing) || bytes > existing)
                {
                    merged[name] = bytes;
                }
            }

            if (items.Count < PageSize || nextLastStateKey is null)
            {
                return new CollectedNodeCold(rowsSeen);
            }

            lastStateKey = nextLastStateKey;
        }
    }

    private async ValueTask<BatchVerifyOutcome> MeasureProjectColdByIdScanAsync(
        string projectId,
        (string Region, bool Primary)? region,
        CancellationToken cancellationToken)
    {
        var scanned = await ScanProjectColdByIdAsync(projectId, cancellationToken);
        return scanned switch
        {
            Dictionary<string, long> nameToCold when nameToCold.Count > 0 => await VerifyProjectColdBytesAsync(projectId, nameToCold, region, cancellationToken),
            Dictionary<string, long> => 0L,
            BillingStorageError failure => failure,
        };
    }

    private async ValueTask<ColdScanOutcome> ScanProjectColdByIdAsync(string projectId, CancellationToken cancellationToken)
    {
        var nameToCold = new Dictionary<string, long>(StringComparer.Ordinal);
        var filter = new FilterNode(FilterOperator.And, Children: [Eq("project_id", projectId), Eq("tier", StorageTier.Cold)]);
        var request = new QueryRequest(
            Where: filter,
            Sort: [new SortSpec("id")],
            Select: ["database_key", "database_name", "raw_bytes", "compressed_bytes"],
            Limit: PageSize,
            IncludeTotal: false);
        string? cursor = null;
        do
        {
            var page = await _engine.QueryAsync(Db, TieredStorageStore.Collection, request with { Cursor = cursor }, cancellationToken);
            cursor = null;
            BillingStorageError? failure = page switch
            {
                QueryResponse response => CollectColdPage(projectId, response, nameToCold, out cursor),
                CollectionNotFound => null,
                EngineValidationFailure v => new BillingStorageError(v.Message),
                StorageFailure s => new BillingStorageError(s.Detail),
            };
            if (failure is { } failed)
            {
                return failed;
            }
        }
        while (cursor is not null);

        return nameToCold;
    }

    private static BillingStorageError? CollectColdPage(
        string projectId,
        QueryResponse response,
        Dictionary<string, long> nameToCold,
        out string? cursor)
    {
        cursor = response.Items.Count < PageSize ? null : response.NextCursor;
        for (var i = 0; i < response.Items.Count; i++)
        {
            var state = response.Items[i];
            var key = SystemDocuments.ReadRequiredString(state, "database_key");
            var name = OptionalString(state.Data, "database_name") ?? TryExtractDatabaseName(projectId, key);
            if (string.IsNullOrEmpty(name) || !string.Equals(SystemStore.ResolveEngineKey(projectId, name), key, StringComparison.Ordinal))
            {
                continue;
            }

            var bytes = ReadColdRowBytes(state.Data);
            if (bytes <= 0)
            {
                continue;
            }

            if (!nameToCold.TryGetValue(name, out var existing) || bytes > existing)
            {
                nameToCold[name] = bytes;
            }
        }

        return null;
    }

    private async ValueTask<BatchVerifyOutcome> VerifyProjectColdBytesAsync(
        string projectId,
        Dictionary<string, long> nameToCold,
        (string Region, bool Primary)? region,
        CancellationToken cancellationToken)
    {
        var total = 0L;
        var names = nameToCold.Keys.ToArray();
        foreach (var batch in names.Chunk(ColdVerifyBatchSize))
        {
            var batchSum = 0L;
            for (var i = 0; i < batch.Length; i++)
            {
                batchSum += nameToCold[batch[i]];
            }

            var filter = new FilterNode(
                FilterOperator.And,
                Children: [Eq("project_id", projectId), InStrings("name", batch)]);
            BatchFastCheckOutcome fastCheck = region is null
                ? await _engine.CountDocumentsAsync(Db, DatabasesCol, filter, cancellationToken) switch
                {
                    long count when count == batch.Length => batchSum,
                    long count when count == 0 => 0L,
                    long => new BatchNeedsQuery(),
                    CollectionNotFound nf => new BillingStorageError($"Collection '{nf.Name}' not found."),
                    EngineValidationFailure v => new BillingStorageError(v.Message),
                    StorageFailure s => new BillingStorageError(s.Detail),
                }
                : await _engine.AggregateAsync(
                    Db,
                    DatabasesCol,
                    new AggregateRequest(Where: filter, GroupBy: ["regions"], Metrics: [new AggregateMetric("total", AggregateFunction.Count)]),
                    cancellationToken) switch
                {
                    AggregateResponse response => EvaluateRegionalColdBatch(response.Rows, batch.Length, batchSum, region.Value),
                    CollectionNotFound nf => new BillingStorageError($"Collection '{nf.Name}' not found."),
                    EngineValidationFailure v => new BillingStorageError(v.Message),
                    StorageFailure s => new BillingStorageError(s.Detail),
                };

            var batchOutcome = fastCheck switch
            {
                long resolved => (BatchVerifyOutcome)resolved,
                BatchNeedsQuery => await QueryVerifiedColdBatchAsync(filter, batch.Length, nameToCold, region, cancellationToken),
                BillingStorageError failure => failure,
            };
            var batchError = batchOutcome switch
            {
                long verifiedBytes => AddLong(ref total, verifiedBytes),
                BillingStorageError failure => failure,
            };
            if (batchError is { } failed)
            {
                return failed;
            }
        }

        return total;
    }

    private async ValueTask<BatchVerifyOutcome> QueryVerifiedColdBatchAsync(
        FilterNode filter,
        int limit,
        Dictionary<string, long> nameToCold,
        (string Region, bool Primary)? region,
        CancellationToken cancellationToken)
    {
        string[] select = region is null ? ["name"] : ["name", "regions"];
        var verified = await _engine.QueryAsync(
            Db,
            DatabasesCol,
            new QueryRequest(Where: filter, Select: select, Limit: limit, IncludeTotal: false),
            cancellationToken);
        return verified switch
        {
            QueryResponse response => SumVerifiedColdBatch(response.Items, nameToCold, region),
            CollectionNotFound nf => new BillingStorageError($"Collection '{nf.Name}' not found."),
            EngineValidationFailure v => new BillingStorageError(v.Message),
            StorageFailure s => new BillingStorageError(s.Detail),
        };
    }

    private static string[] ColdSelectFields(ProjectColdNode node) =>
        node.RawCount == node.Count
            ? ["state_key", "database_name", "raw_bytes"]
            : node.RawCount == 0
                ? ["state_key", "database_name", "compressed_bytes"]
                : ["state_key", "database_name", "raw_bytes", "compressed_bytes"];

    private static FilterNode BuildStateKeyRangeFilter(string projectId, string prefix, string upper, string? lastStateKey) =>
        lastStateKey is null
            ? new FilterNode(
                FilterOperator.And,
                Children:
                [
                    Gte("state_key", prefix),
                    Lt("state_key", upper),
                    Eq("project_id", projectId),
                    Eq("tier", StorageTier.Cold),
                ])
            : new FilterNode(
                FilterOperator.And,
                Children:
                [
                    Gt("state_key", lastStateKey),
                    Lt("state_key", upper),
                    Eq("project_id", projectId),
                    Eq("tier", StorageTier.Cold),
                ]);

    private static long ReadColdRowBytes(IReadOnlyDictionary<string, JsonElement> data) =>
        OptionalLong(data, "raw_bytes") ?? OptionalLong(data, "compressed_bytes") ?? 0L;

    private static BillingStorageError? SetItems(out IReadOnlyList<StoredDocument>? target, IReadOnlyList<StoredDocument> items)
    {
        target = items;
        return null;
    }

    private static BillingStorageError? SetEmptyItems(out IReadOnlyList<StoredDocument>? target)
    {
        target = [];
        return null;
    }

    private static BillingStorageError? AddLong(ref long total, long delta)
    {
        total += delta;
        return null;
    }

    private static BillingStorageError? SetLong(out long target, long value)
    {
        target = value;
        return null;
    }

    private static BillingStorageError? SetError(out long target, BillingStorageError failure)
    {
        target = 0;
        return failure;
    }

    private static BatchFastCheckOutcome EvaluateRegionalColdBatch(
        IReadOnlyList<IReadOnlyDictionary<string, JsonElement>> rows,
        int expectedCount,
        long batchSum,
        (string Region, bool Primary) sample)
    {
        var foundTotal = 0L;
        var matchedTotal = 0L;
        for (var i = 0; i < rows.Count; i++)
        {
            var rowCount = OptionalLong(rows[i], "total") ?? 0L;
            foundTotal += rowCount;
            if (MatchesRegion(rows[i], sample))
            {
                matchedTotal += rowCount;
            }
        }

        if (matchedTotal == 0)
        {
            return 0L;
        }

        return foundTotal == expectedCount && matchedTotal == expectedCount
            ? batchSum
            : new BatchNeedsQuery();
    }

    private static BatchVerifyOutcome SumVerifiedColdBatch(
        IReadOnlyList<StoredDocument> items,
        Dictionary<string, long> nameToCold,
        (string Region, bool Primary)? region)
    {
        var sum = 0L;
        for (var i = 0; i < items.Count; i++)
        {
            var doc = items[i];
            if (region is { } sample && !MatchesRegion(doc.Data, sample))
            {
                continue;
            }

            var name = SystemDocuments.ReadRequiredString(doc, "name");
            if (nameToCold.TryGetValue(name, out var bytes))
            {
                sum += bytes;
            }
        }

        return sum;
    }

    private async ValueTask<LongOutcome> MeasureHotColdOverlapAsync(
        List<string> hotKeys,
        string[] coldNodeIds,
        CancellationToken cancellationToken)
    {
        var stateKeys = new List<string>(hotKeys.Count * coldNodeIds.Length);
        for (var i = 0; i < hotKeys.Count; i++)
        {
            for (var n = 0; n < coldNodeIds.Length; n++)
            {
                stateKeys.Add(TieredStorageStore.StateKey(coldNodeIds[n], hotKeys[i]));
            }
        }

        var maxByKey = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var batch in stateKeys.Chunk(ColdVerifyBatchSize))
        {
            var filter = new FilterNode(
                FilterOperator.And,
                Children: [InStrings("state_key", batch), Eq("tier", StorageTier.Cold)]);
            var res = await _engine.QueryAsync(
                Db,
                TieredStorageStore.Collection,
                new QueryRequest(
                    Where: filter,
                    Select: ["database_key", "raw_bytes", "compressed_bytes"],
                    Limit: batch.Length,
                    IncludeTotal: false),
                cancellationToken);
            var failure = res switch
            {
                QueryResponse response => CollectHotOverlap(response.Items, maxByKey),
                CollectionNotFound => null,
                EngineValidationFailure v => new BillingStorageError(v.Message),
                StorageFailure s => new BillingStorageError(s.Detail),
            };
            if (failure is { } failed)
            {
                return failed;
            }
        }

        var total = 0L;
        foreach (var bytes in maxByKey.Values)
        {
            total += bytes;
        }

        return total;
    }

    private static BillingStorageError? CollectHotOverlap(IReadOnlyList<StoredDocument> items, Dictionary<string, long> maxByKey)
    {
        for (var i = 0; i < items.Count; i++)
        {
            var state = items[i];
            var key = SystemDocuments.ReadRequiredString(state, "database_key");
            var bytes = ReadColdRowBytes(state.Data);
            if (bytes > 0 && (!maxByKey.TryGetValue(key, out var existing) || bytes > existing))
            {
                maxByKey[key] = bytes;
            }
        }

        return null;
    }

    private static string? TryExtractDatabaseName(string projectId, string databaseKey)
    {
        if (PlatformIdentity.IsPlatformProject(projectId))
        {
            if (string.Equals(databaseKey, PlatformStorage.SystemDb, StringComparison.Ordinal))
            {
                return PlatformIdentity.SystemDatabaseName;
            }

            if (PlatformStorage.IsSplit && string.Equals(databaseKey, PlatformStorage.AuthDbKey, StringComparison.Ordinal))
            {
                return PlatformIdentity.AuthDatabaseName;
            }

            if (PlatformStorage.IsSplit && string.Equals(databaseKey, PlatformStorage.DashboardDbKey, StringComparison.Ordinal))
            {
                return PlatformIdentity.DashboardDatabaseName;
            }
        }

        var prefix = SystemStore.ProjectDbKey(projectId, string.Empty);
        return databaseKey.StartsWith(prefix, StringComparison.Ordinal) && databaseKey.Length > prefix.Length
            ? databaseKey[prefix.Length..]
            : null;
    }
}
