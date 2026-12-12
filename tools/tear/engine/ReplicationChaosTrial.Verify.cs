using System.Text.Json;
using System.Text.Json.Nodes;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;

namespace TerraScale.TearHost;

public sealed partial class ReplicationChaosTrial
{
    private void AssertHlcMonotonic()
    {
        foreach (var node in _nodes)
        {
            var current = node.Engine.Clock.Current();
            if (current < node.LastHlc)
            {
                throw new AssertFailureException("chaos-hlc-monotonic", $"HLC on {node.Name} moved backward: {node.LastHlc} -> {current}");
            }

            node.LastHlc = current;
        }
    }

    private async Task AssertConvergedAsync()
    {
        var stateA = await DrainedStateAsync(_nodes[0]).ConfigureAwait(false);
        var stateB = await DrainedStateAsync(_nodes[1]).ConfigureAwait(false);
        var stateC = await DrainedStateAsync(_nodes[2]).ConfigureAwait(false);

        if (stateA.Documents != stateB.Documents || stateA.Documents != stateC.Documents)
        {
            throw new AssertFailureException(
                "chaos-convergence-docs",
                "3-node documents diverged after full drain",
                stateA.Documents,
                $"nodeB={stateB.Documents} nodeC={stateC.Documents}");
        }

        if (stateA.Fields != stateB.Fields || stateA.Fields != stateC.Fields)
        {
            throw new AssertFailureException(
                "chaos-convergence-fields",
                "3-node schema fields diverged after full drain",
                stateA.Fields,
                $"nodeB={stateB.Fields} nodeC={stateC.Fields}");
        }

        if (stateA.Indexes != stateB.Indexes || stateA.Indexes != stateC.Indexes)
        {
            throw new AssertFailureException(
                "chaos-convergence-indexes",
                "3-node declared indexes diverged after full drain",
                stateA.Indexes,
                $"nodeB={stateB.Indexes} nodeC={stateC.Indexes}");
        }

        if (stateA != stateB || stateA != stateC)
        {
            throw new AssertFailureException(
                "chaos-convergence-versions",
                "3-node origin HLC watermarks diverged after full drain",
                $"{stateA.HlcA}/{stateA.HlcB}/{stateA.HlcC}",
                $"nodeB={stateB.HlcA}/{stateB.HlcB}/{stateB.HlcC} nodeC={stateC.HlcA}/{stateC.HlcB}/{stateC.HlcC}");
        }
    }

    private async Task<ChaosState> DrainedStateAsync(NodeState node)
    {
        var inbound = _nodes.Where(peer => peer != node && _links[(peer.Name, node.Name)].Pending.Count > 0).ToArray();
        if (inbound.Length == 0)
        {
            await DrainNodeAsync(node.Engine).ConfigureAwait(false);
            await VerifyIndexConsistencyAsync(node.Engine).ConfigureAwait(false);
            return await ReadStateAsync(node.Engine).ConfigureAwait(false);
        }

        var probeDir = Path.Combine(_rootDirectory, "probe-" + node.Name);
        try
        {
            await EngineHelpers.PrepareDirectoryAsync(probeDir).ConfigureAwait(false);
            await using var probe = new DocumentEngine(probeDir, new ManualTimeProvider(node.Clock.Now), node.Name, 4);
            var path = probe.ResolveDatabasePath(EngineHelpers.DatabaseKey);
            var exported = await node.Engine.ExportSnapshotAsync(EngineHelpers.DatabaseKey, path, durable: false).ConfigureAwait(false);
            _ = exported switch
            {
                SnapshotExported snapshot => snapshot,
                SnapshotNotFound => throw new AssertFailureException("chaos-snapshot", $"Database absent on {node.Name}"),
                StorageFailure failure => throw new DefectException("export snapshot: " + failure.Detail),
            };

            foreach (var peer in inbound)
            {
                var pending = _links[(peer.Name, node.Name)].Pending;
                await ApplyBatchAsync(probe, pending, peer.RestoreEpoch, peer.Name, allowParked: true).ConfigureAwait(false);
            }

            await DrainNodeAsync(probe).ConfigureAwait(false);
            await VerifyIndexConsistencyAsync(probe).ConfigureAwait(false);
            return await ReadStateAsync(probe).ConfigureAwait(false);
        }
        finally
        {
            await EngineHelpers.DeleteDirectoryAsync(probeDir).ConfigureAwait(false);
        }
    }

    private async Task DrainAllNodesAsync()
    {
        foreach (var node in _nodes)
        {
            await DrainNodeAsync(node.Engine).ConfigureAwait(false);
        }
    }

    private static async Task DrainNodeAsync(DocumentEngine engine)
    {
        for (var pass = 0; pass < 8; pass++)
        {
            var outcome = await engine.DrainParkedOpsAsync(EngineHelpers.DatabaseKey).ConfigureAwait(false);
            var drained = outcome switch
            {
                ParkedOpsDrained d => d,
                StorageFailure f => throw new DefectException("drain parked ops: " + f.Detail),
                _ => throw new DefectException("drain parked ops: unexpected outcome"),
            };
            if (drained.Complete || drained.Applied == 0)
            {
                return;
            }
        }
    }

    private static async Task VerifyIndexConsistencyAsync(DocumentEngine engine)
    {
        var all = await EngineHelpers.QueryItemsAsync(engine).ConfigureAwait(false);
        var filteredOutcome = await engine.QueryAsync(
            EngineHelpers.DatabaseKey,
            EngineHelpers.CollectionName,
            new QueryRequest(
                Where: new FilterNode(FilterOperator.Gte, "score", EngineHelpers.ParseElement("1")),
                Sort: [new SortSpec("score", SortDirection.Asc), new SortSpec("title", SortDirection.Asc)],
                Limit: 100)).ConfigureAwait(false);
        var filtered = EngineHelpers.RequireQuery(filteredOutcome, "indexed score query");
        var expected = all.Where(static d => d.Data.TryGetValue("score", out var s) && s.ValueKind == JsonValueKind.Number && s.GetInt32() >= 1)
            .OrderBy(static d => d.Data["score"].GetInt32())
            .ThenBy(static d => d.Data["title"].GetString(), StringComparer.Ordinal)
            .ToArray();

        if (filtered.Count != expected.Length)
        {
            throw new AssertFailureException("chaos-index-query", $"indexed score query count mismatch on {engine.NodeId}: expected {expected.Length}, got {filtered.Count}");
        }

        for (var i = 0; i < expected.Length; i++)
        {
            if (EngineHelpers.CanonicalDoc(filtered[i]) != EngineHelpers.CanonicalDoc(expected[i]))
            {
                throw new AssertFailureException("chaos-index-query", $"indexed score query row {i} mismatch on {engine.NodeId}");
            }
        }
    }

    private static async Task<ChaosState> ReadStateAsync(DocumentEngine engine)
    {
        var docs = await EngineHelpers.QueryItemsAsync(engine).ConfigureAwait(false);
        var schema = await RequireCollectionAsync(engine).ConfigureAwait(false);
        var hlcA = RequirePosition(await engine.GetOriginMaxHlcAsync(EngineHelpers.DatabaseKey, "nodeA").ConfigureAwait(false));
        var hlcB = RequirePosition(await engine.GetOriginMaxHlcAsync(EngineHelpers.DatabaseKey, "nodeB").ConfigureAwait(false));
        var hlcC = RequirePosition(await engine.GetOriginMaxHlcAsync(EngineHelpers.DatabaseKey, "nodeC").ConfigureAwait(false));

        var canonicalDocs = string.Join(";", docs.Select(EngineHelpers.CanonicalDoc).Order(StringComparer.Ordinal));
        var canonicalFields = string.Join(",", schema.Fields.OrderBy(static f => f.Name, StringComparer.Ordinal).Select(static f => $"{f.Name}:{f.Type}"));
        var canonicalIndexes = string.Join(",", schema.Indexes.OrderBy(static i => i.Name, StringComparer.Ordinal).Select(static i => $"{i.Name}:[{string.Join("+", i.Fields)}]:{i.Unique}"));

        return new ChaosState(canonicalDocs, canonicalFields, canonicalIndexes, hlcA, hlcB, hlcC);
    }

    private static async Task<CollectionDefinition> RequireCollectionAsync(DocumentEngine engine)
    {
        var outcome = await engine.GetCollectionAsync(EngineHelpers.DatabaseKey, EngineHelpers.CollectionName).ConfigureAwait(false);
        return outcome switch
        {
            CollectionDefinition def => def,
            CollectionNotFound m => throw new AssertFailureException("chaos-schema", $"collection '{m.Name}' missing on {engine.NodeId}"),
            StorageFailure f => throw new DefectException("get collection: " + f.Detail),
        };
    }

    private static async Task<ApplyRemoteBatchResult> ApplyBatchAsync(
        DocumentEngine target,
        IReadOnlyList<OpLogEntry> entries,
        long restoreEpoch,
        string sourcePeer,
        bool allowParked)
    {
        var outcome = await target.ApplyRemoteBatchAsync(
            EngineHelpers.DatabaseKey, entries, restoreEpoch, sourcePeer, PeerCursorAdvance.WhenContiguous).ConfigureAwait(false);
        var result = outcome switch
        {
            ApplyRemoteBatchResult batch => batch,
            ApplyRemoteBatchPartial partial => throw new DefectException("apply remote batch partial: " + partial.Failure.Detail),
            StorageFailure failure => throw new DefectException("apply remote batch: " + failure.Detail),
        };
        var handled = result.AppliedCount + result.DuplicateCount + result.SupersededCount + result.ParkedCount;
        if (handled < entries.Count || result.DeferredCount != 0 || result.StallReason is not null || (!allowParked && result.ParkedCount != 0))
        {
            throw new AssertFailureException("chaos-delivery", $"{sourcePeer} -> {target.NodeId} expected >= {entries.Count} handled, got {result}");
        }

        return result;
    }

    private static async Task<OpLogBatch> ReadLogAsync(DocumentEngine engine, long afterSeq)
    {
        List<OpLogEntry>? entries = null;
        while (true)
        {
            var outcome = await engine.PullLocalOpLogBatchAsync(EngineHelpers.DatabaseKey, afterSeq, 50, 10_000_000).ConfigureAwait(false);
            var page = outcome switch
            {
                OpLogBatch batch => batch,
                DatabaseNotLocal => throw new AssertFailureException("chaos-capture", $"Database absent on {engine.NodeId}"),
                StorageFailure failure => throw new DefectException("pull op-log: " + failure.Detail),
                _ => throw new DefectException("pull op-log: unexpected outcome"),
            };
            if (!page.HasMore && entries is null)
            {
                return page;
            }

            entries ??= [];
            entries.AddRange(page.Entries);
            if (!page.HasMore)
            {
                return page with { Entries = entries };
            }

            afterSeq = page.Entries[^1].Seq;
        }
    }

    private static long RequirePosition(PeerCursorOutcome outcome) => outcome switch
    {
        long position => position,
        StorageFailure failure => throw new DefectException("replication position: " + failure.Detail),
    };

    private int TotalPending() => _links.Values.Sum(static l => l.Pending.Count);

    private NodeState NodeByName(string name) =>
        _byName.TryGetValue(name, out var node)
            ? node
            : throw new DefectException("unknown replication-chaos node '" + name + "'");

    private int Counter(string node, string id)
    {
        var key = node + ":" + id;
        return _counters.TryGetValue(key, out var count) ? count : 0;
    }

    private void Bump(string node, string id) => _counters[node + ":" + id] = Counter(node, id) + 1;

    private async Task DisposeCoreAsync()
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        foreach (var node in _nodes)
        {
            await node.Engine.DisposeAsync().ConfigureAwait(false);
            await EngineHelpers.DeleteDirectoryAsync(node.Directory).ConfigureAwait(false);
        }

        await EngineHelpers.DeleteDirectoryAsync(_rootDirectory).ConfigureAwait(false);
    }

    private static string ReadString(JsonElement action, string field) =>
        action.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static JsonObject Choice(JsonObject action, int weight) =>
        new()
        {
            ["weight"] = weight,
            ["action"] = action,
        };
}
