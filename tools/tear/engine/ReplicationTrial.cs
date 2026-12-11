using System.Text.Json;
using System.Text.Json.Nodes;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;

namespace TerraScale.TearHost;

public sealed class ReplicationTrial : ITearTest
{
    private readonly NodeState _a;
    private readonly NodeState _b;
    private readonly string _rootDirectory;
    private readonly Dictionary<string, int> _counters = new(StringComparer.Ordinal);
    private bool _closed;

    private ReplicationTrial(NodeState a, NodeState b, string rootDirectory, bool bug)
    {
        _a = a;
        _b = b;
        _rootDirectory = rootDirectory;
        Bug = bug;
    }

    public string Id => "replication-convergence";

    public bool Bug { get; }

    private sealed class NodeState(
        string name,
        DocumentEngine engine,
        TrialClock clock,
        string directory)
    {
        public string Name { get; } = name;

        public DocumentEngine Engine { get; } = engine;

        public TrialClock Clock { get; } = clock;

        public string Directory { get; } = directory;

        public long CaptureCursor { get; set; }

        public List<PendingBatch> Pending { get; } = [];

        public List<PendingBatch> Delivered { get; } = [];

        public long LastHlc { get; set; }
    }

    private sealed record PendingBatch(
        NodeState From,
        NodeState To,
        IReadOnlyList<OpLogEntry> Entries,
        long RestoreEpoch)
    {
        public long FirstSeq => Entries.Count > 0 ? Entries[0].Seq : 0;
    }

    private readonly record struct DeliverCounts(int Applied, int Duplicate, int Superseded, int Deferred, int Parked);

    public static async Task<ReplicationTrial> OpenAsync(TearRequest request)
    {
        var root = Path.Combine(request.DataDir, "replication-convergence");
        var dirA = Path.Combine(root, "nodeA");
        var dirB = Path.Combine(root, "nodeB");
        await EngineHelpers.PrepareDirectoryAsync(dirA).ConfigureAwait(false);
        await EngineHelpers.PrepareDirectoryAsync(dirB).ConfigureAwait(false);
        var clockA = new TrialClock(request.NowNs);
        var clockB = new TrialClock(request.NowNs);
        var engineA = new DocumentEngine(dirA, clockA.Provider, "nodeA", 4);
        var engineB = new DocumentEngine(dirB, clockB.Provider, "nodeB", 4);
        var nodeA = new NodeState("nodeA", engineA, clockA, dirA);
        var nodeB = new NodeState("nodeB", engineB, clockB, dirB);
        var trial = new ReplicationTrial(nodeA, nodeB, root, request.Bug is not null);
        try
        {
            await EngineHelpers.CreateItemsCollectionAsync(engineA).ConfigureAwait(false);
            var pull = await PullBatchAsync(engineA, 0).ConfigureAwait(false);
            var setupBatch = pull ?? throw new DefectException("replication setup: no op-log batch from nodeA");
            var applied = await ApplyBatchAsync(engineB, setupBatch.Entries, setupBatch.RestoreEpoch, "nodeA").ConfigureAwait(false);
            _ = applied;
            nodeA.CaptureCursor = setupBatch.LastSeq;
            var pullB = await PullBatchAsync(engineB, 0).ConfigureAwait(false);
            nodeB.CaptureCursor = pullB?.LastSeq ?? 0;
            nodeA.LastHlc = engineA.Clock.Current();
            nodeB.LastHlc = engineB.Clock.Current();
        }
        catch
        {
            await trial.DisposeCoreAsync().ConfigureAwait(false);
            throw;
        }

        return trial;
    }

    public void SyncClock(ulong nowNs)
    {
        _a.Clock.Sync(nowNs);
        _b.Clock.Sync(nowNs);
    }

    public async Task<JsonElement> ChoicesAsync()
    {
        await CaptureAllAsync().ConfigureAwait(false);
        var docsA = await EngineHelpers.QueryItemsAsync(_a.Engine).ConfigureAwait(false);
        var docsB = await EngineHelpers.QueryItemsAsync(_b.Engine).ConfigureAwait(false);
        var choices = new JsonArray();
        AddNodeChoices(choices, _a, docsA);
        AddNodeChoices(choices, _b, docsB);
        AddDeliverChoices(choices, _a, _b);
        AddDeliverChoices(choices, _b, _a);
        choices.Add(Choice(new JsonObject { ["op"] = "sync" }, weight: 2));
        if (_a.Pending.Count == 0)
        {
            choices.Add(Choice(new JsonObject { ["op"] = "compact", ["node"] = "nodeA" }, weight: 1));
        }

        if (_b.Pending.Count == 0)
        {
            choices.Add(Choice(new JsonObject { ["op"] = "compact", ["node"] = "nodeB" }, weight: 1));
        }

        return EngineHelpers.ToElement(new JsonObject { ["choices"] = choices });
    }

    public async Task<JsonElement> ActAsync(JsonElement action)
    {
        await CaptureAllAsync().ConfigureAwait(false);
        var op = ReadString(action, "op");
        var nodeName = ReadString(action, "node");
        var id = ReadString(action, "id");
        var result = op switch
        {
            "create" => await WriteOnNodeAsync(NodeByName(nodeName), "create", id, action).ConfigureAwait(false),
            "patch" => await WriteOnNodeAsync(NodeByName(nodeName), "patch", id, action).ConfigureAwait(false),
            "delete" => await WriteOnNodeAsync(NodeByName(nodeName), "delete", id, action).ConfigureAwait(false),
            "advance" => AdvanceNode(nodeName, action),
            "deliver" => await DeliverActionAsync(action).ConfigureAwait(false),
            "sync" => await SyncActionAsync().ConfigureAwait(false),
            "compact" => await CompactActionAsync(nodeName).ConfigureAwait(false),
            _ => throw new DefectException("unknown replication action op '" + op + "'"),
        };
        await CaptureAllAsync().ConfigureAwait(false);
        AssertHlcMonotonic();
        if (_a.Pending.Count == 0 && _b.Pending.Count == 0)
        {
            await AssertConvergedAsync().ConfigureAwait(false);
        }

        return EngineHelpers.ToElement(result);
    }

    public async Task<JsonElement> SettleAsync()
    {
        await CaptureAllAsync().ConfigureAwait(false);
        var liveA = await EngineHelpers.LiveSnapshotAsync(_a.Engine).ConfigureAwait(false);
        var liveB = await EngineHelpers.LiveSnapshotAsync(_b.Engine).ConfigureAwait(false);
        var result = new JsonObject
        {
            ["nodeA"] = EngineHelpers.SnapshotJson(liveA),
            ["nodeB"] = EngineHelpers.SnapshotJson(liveB),
        };
        return EngineHelpers.ToElement(result);
    }

    public async Task CheckAsync()
    {
        await CaptureAllAsync().ConfigureAwait(false);
        AssertHlcMonotonic();
        if (_a.Pending.Count == 0 && _b.Pending.Count == 0)
        {
            await AssertConvergedAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync() => await DisposeCoreAsync().ConfigureAwait(false);

    private void AddNodeChoices(JsonArray choices, NodeState node, IReadOnlyList<StoredDocument> docs)
    {
        var present = new HashSet<string>(StringComparer.Ordinal);
        var byId = new Dictionary<string, StoredDocument>(StringComparer.Ordinal);
        for (var i = 0; i < docs.Count; i++)
        {
            present.Add(docs[i].Id);
            byId[docs[i].Id] = docs[i];
        }

        foreach (var id in EngineHelpers.Pool)
        {
            var count = Counter(node.Name, id);
            if (!present.Contains(id))
            {
                choices.Add(Choice(new JsonObject
                {
                    ["op"] = "create",
                    ["node"] = node.Name,
                    ["id"] = id,
                    ["doc"] = EngineHelpers.MakeDoc(id, count),
                }, weight: 2));
                continue;
            }

            var current = byId[id];
            var score = current.Data.TryGetValue("score", out var scoreElement) && scoreElement.ValueKind == JsonValueKind.Number
                ? scoreElement.GetInt32()
                : 0;
            choices.Add(Choice(new JsonObject
            {
                ["op"] = "patch",
                ["node"] = node.Name,
                ["id"] = id,
                ["doc"] = new JsonObject { ["score"] = (score + 1) % 4 },
            }, weight: 2));
            choices.Add(Choice(new JsonObject
            {
                ["op"] = "patch",
                ["node"] = node.Name,
                ["id"] = id,
                ["doc"] = new JsonObject
                {
                    ["meta"] = new JsonObject
                    {
                        ["x"] = count + 1,
                        ["y"] = id,
                    },
                },
            }, weight: 1));
            choices.Add(Choice(new JsonObject
            {
                ["op"] = "delete",
                ["node"] = node.Name,
                ["id"] = id,
            }, weight: 1));
        }

        choices.Add(Choice(new JsonObject
        {
            ["op"] = "advance",
            ["node"] = node.Name,
            ["ms"] = 5,
        }, weight: 1));
    }

    private static void AddDeliverChoices(JsonArray choices, NodeState from, NodeState to)
    {
        var take = Math.Min(6, from.Pending.Count);
        for (var i = 0; i < take; i++)
        {
            choices.Add(Choice(new JsonObject
            {
                ["op"] = "deliver",
                ["from"] = from.Name,
                ["to"] = to.Name,
                ["seq"] = from.Pending[i].FirstSeq,
            }, weight: 3));
        }

        if (from.Delivered.Count > 0)
        {
            choices.Add(Choice(new JsonObject
            {
                ["op"] = "deliver",
                ["from"] = from.Name,
                ["to"] = to.Name,
                ["seq"] = from.Delivered[^1].FirstSeq,
            }, weight: 1));
        }
    }

    private async Task<JsonObject> WriteOnNodeAsync(NodeState node, string op, string id, JsonElement action)
    {
        switch (op)
        {
            case "create":
            {
                var payload = EngineHelpers.ParseElement(action.GetProperty("doc").GetRawText());
                var outcome = await node.Engine.InsertDocumentAsync(EngineHelpers.DatabaseKey, EngineHelpers.CollectionName, payload, id).ConfigureAwait(false);
                _ = EngineHelpers.RequireStored(outcome, "create " + id + " on " + node.Name);
                break;
            }

            case "patch":
            {
                var payload = EngineHelpers.ParseElement(action.GetProperty("doc").GetRawText());
                var outcome = await node.Engine.UpdateDocumentAsync(EngineHelpers.DatabaseKey, EngineHelpers.CollectionName, id, payload, partial: true).ConfigureAwait(false);
                _ = EngineHelpers.RequireStored(outcome, "patch " + id + " on " + node.Name);
                break;
            }

            case "delete":
            {
                var outcome = await node.Engine.DeleteDocumentAsync(EngineHelpers.DatabaseKey, EngineHelpers.CollectionName, id).ConfigureAwait(false);
                _ = EngineHelpers.RequireDeleted(outcome, "delete " + id + " on " + node.Name);
                break;
            }

            default:
                throw new DefectException("unknown write op '" + op + "'");
        }

        Bump(node.Name, id);
        return new JsonObject
        {
            ["op"] = op,
            ["node"] = node.Name,
            ["id"] = id,
            ["outcome"] = "stored",
        };
    }

    private JsonObject AdvanceNode(string nodeName, JsonElement action)
    {
        var node = NodeByName(nodeName);
        var ms = action.TryGetProperty("ms", out var msElement) && msElement.TryGetInt64(out var value) ? value : 0;
        node.Clock.Advance(ms);
        return new JsonObject
        {
            ["op"] = "advance",
            ["node"] = node.Name,
            ["ms"] = ms,
        };
    }

    private async Task<JsonObject> DeliverActionAsync(JsonElement action)
    {
        var from = NodeByName(ReadString(action, "from"));
        var to = NodeByName(ReadString(action, "to"));
        var seq = action.TryGetProperty("seq", out var seqElement) && seqElement.TryGetInt64(out var seqValue) ? seqValue : -1;
        var batch = FindBatch(from, seq);
        if (batch is null)
        {
            return new JsonObject
            {
                ["op"] = "deliver",
                ["from"] = from.Name,
                ["to"] = to.Name,
                ["delivered"] = 0,
                ["applied"] = 0,
            };
        }

        var counts = await DeliverBatchAsync(batch).ConfigureAwait(false);
        return new JsonObject
        {
            ["op"] = "deliver",
            ["from"] = from.Name,
            ["to"] = to.Name,
            ["delivered"] = batch.Entries.Count,
            ["applied"] = counts.Applied,
            ["duplicate"] = counts.Duplicate,
            ["superseded"] = counts.Superseded,
            ["deferred"] = counts.Deferred,
            ["parked"] = counts.Parked,
        };
    }

    private async Task<JsonObject> SyncActionAsync()
    {
        var total = 0;
        var applied = 0;
        for (var round = 0; round < 10; round++)
        {
            await CaptureAllAsync().ConfigureAwait(false);
            if (_a.Pending.Count == 0 && _b.Pending.Count == 0)
            {
                break;
            }

            while (_a.Pending.Count > 0)
            {
                var batch = _a.Pending[0];
                total += batch.Entries.Count;
                applied += (await DeliverBatchAsync(batch).ConfigureAwait(false)).Applied;
            }

            while (_b.Pending.Count > 0)
            {
                var batch = _b.Pending[0];
                total += batch.Entries.Count;
                applied += (await DeliverBatchAsync(batch).ConfigureAwait(false)).Applied;
            }
        }

        return new JsonObject
        {
            ["op"] = "sync",
            ["delivered"] = total,
            ["applied"] = applied,
        };
    }

    private async Task<JsonObject> CompactActionAsync(string nodeName)
    {
        var node = NodeByName(nodeName);
        var summaryOutcome = await node.Engine.GetReplicationSummaryAsync(EngineHelpers.DatabaseKey).ConfigureAwait(false);
        var summary = summaryOutcome switch
        {
            DatabaseReplicationSummary value => value,
            StorageFailure failure => throw new DefectException("replication summary: " + failure.Detail),
        };
        var plan = new OpLogCompactionPlan(
            summary.RestoreEpoch,
            [],
            node.Clock.Now.AddDays(1),
            long.MaxValue,
            BatchSize: 100,
            MaxBatches: 10,
            BatchPause: TimeSpan.Zero);
        var outcome = await node.Engine.CompactOpLogAsync(EngineHelpers.DatabaseKey, plan).ConfigureAwait(false);
        var removed = outcome switch
        {
            OpLogCompactionPass pass => pass.Removed,
            OpLogCompactionCold => -1,
            OpLogEpochMoved => -1,
            StorageFailure failure => throw new DefectException("compact op-log: " + failure.Detail),
        };
        return new JsonObject
        {
            ["op"] = "compact",
            ["node"] = node.Name,
            ["removed"] = removed,
        };
    }

    private async Task<DeliverCounts> DeliverBatchAsync(PendingBatch batch)
    {
        var entries = Bug
            ? batch.Entries.Where(static e => e.Kind != OpLogKinds.DocumentDelete).ToList()
            : batch.Entries;
        var counts = new DeliverCounts(0, 0, 0, 0, 0);
        if (entries.Count > 0)
        {
            counts = await ApplyBatchAsync(batch.To.Engine, entries, batch.RestoreEpoch, batch.From.Name).ConfigureAwait(false);
        }

        batch.From.Pending.Remove(batch);
        if (entries.Count > 0 && !batch.From.Delivered.Contains(batch))
        {
            batch.From.Delivered.Add(batch);
        }

        return counts;
    }

    private async Task CaptureAllAsync()
    {
        await CaptureAsync(_a, _b).ConfigureAwait(false);
        await CaptureAsync(_b, _a).ConfigureAwait(false);
    }

    private static async Task CaptureAsync(NodeState source, NodeState target)
    {
        while (true)
        {
            var batch = await PullBatchAsync(source.Engine, source.CaptureCursor).ConfigureAwait(false);
            if (batch is null || batch.Entries.Count == 0)
            {
                return;
            }

            var filtered = new List<OpLogEntry>();
            for (var i = 0; i < batch.Entries.Count; i++)
            {
                var entry = batch.Entries[i];
                if (string.Equals(entry.OriginNode, source.Name, StringComparison.Ordinal) && IsDocKind(entry.Kind))
                {
                    filtered.Add(entry);
                }
            }

            for (var start = 0; start < filtered.Count; start += 2)
            {
                var count = Math.Min(2, filtered.Count - start);
                var chunk = new List<OpLogEntry>(count);
                for (var i = 0; i < count; i++)
                {
                    chunk.Add(filtered[start + i]);
                }

                source.Pending.Add(new PendingBatch(source, target, chunk, batch.RestoreEpoch));
            }

            source.CaptureCursor = batch.Entries[^1].Seq;
            if (!batch.HasMore)
            {
                return;
            }
        }
    }

    private static bool IsDocKind(string kind) =>
        kind is OpLogKinds.DocumentInsert or OpLogKinds.DocumentUpdate or OpLogKinds.DocumentUpsert or OpLogKinds.DocumentDelete;

    private static async Task<OpLogBatch?> PullBatchAsync(DocumentEngine engine, long afterSeq)
    {
        var outcome = await engine.PullLocalOpLogBatchAsync(EngineHelpers.DatabaseKey, afterSeq, 50, 10_000_000).ConfigureAwait(false);
        return outcome switch
        {
            OpLogBatch batch => batch,
            DatabaseNotLocal => null,
            StorageFailure failure => throw new DefectException("pull op-log: " + failure.Detail),
        };
    }

    private static async Task<DeliverCounts> ApplyBatchAsync(
        DocumentEngine target,
        IReadOnlyList<OpLogEntry> entries,
        long restoreEpoch,
        string sourcePeer)
    {
        var outcome = await target.ApplyRemoteBatchAsync(
            EngineHelpers.DatabaseKey,
            entries,
            restoreEpoch,
            sourcePeerNode: sourcePeer,
            PeerCursorAdvance.ToLastProcessed).ConfigureAwait(false);
        return outcome switch
        {
            ApplyRemoteBatchResult result => new DeliverCounts(
                result.AppliedCount,
                result.DuplicateCount,
                result.SupersededCount,
                result.DeferredCount,
                result.ParkedCount),
            ApplyRemoteBatchPartial partial => throw new DefectException("apply remote batch partial: " + partial.Failure.Detail),
            StorageFailure failure => throw new DefectException("apply remote batch: " + failure.Detail),
        };
    }

    private void AssertHlcMonotonic()
    {
        AssertNodeHlc(_a);
        AssertNodeHlc(_b);
    }

    private static void AssertNodeHlc(NodeState node)
    {
        var current = node.Engine.Clock.Current();
        if (current < node.LastHlc)
        {
            throw new AssertFailureException("hlc-never-backward", $"HLC on {node.Name} moved backward: {node.LastHlc} -> {current}", node.LastHlc.ToString(), current.ToString());
        }

        node.LastHlc = current;
    }

    private async Task AssertConvergedAsync()
    {
        var docsA = await EngineHelpers.QueryItemsAsync(_a.Engine).ConfigureAwait(false);
        var docsB = await EngineHelpers.QueryItemsAsync(_b.Engine).ConfigureAwait(false);
        var canonA = docsA.Select(EngineHelpers.CanonicalDoc).OrderBy(static s => s, StringComparer.Ordinal).ToList();
        var canonB = docsB.Select(EngineHelpers.CanonicalDoc).OrderBy(static s => s, StringComparer.Ordinal).ToList();
        if (!canonA.SequenceEqual(canonB))
        {
            throw new AssertFailureException(
                "replication-convergence",
                "nodes diverge after all pending ops delivered: nodeA=" + string.Join(";", canonA) + " nodeB=" + string.Join(";", canonB),
                string.Join(";", canonA),
                string.Join(";", canonB));
        }

        await AssertOriginVersionAsync("nodeA").ConfigureAwait(false);
        await AssertOriginVersionAsync("nodeB").ConfigureAwait(false);
    }

    private async Task AssertOriginVersionAsync(string origin)
    {
        var outcomeA = await _a.Engine.GetOriginMaxHlcAsync(EngineHelpers.DatabaseKey, origin).ConfigureAwait(false);
        var outcomeB = await _b.Engine.GetOriginMaxHlcAsync(EngineHelpers.DatabaseKey, origin).ConfigureAwait(false);
        var hlcA = RequireOriginHlc(outcomeA, origin + " on nodeA");
        var hlcB = RequireOriginHlc(outcomeB, origin + " on nodeB");
        if (hlcA != hlcB)
        {
            throw new AssertFailureException(
                "replication-versions",
                $"origin {origin} max HLC differs: nodeA={hlcA} nodeB={hlcB}",
                hlcA.ToString(),
                hlcB.ToString());
        }
    }

    private static long RequireOriginHlc(PeerCursorOutcome outcome, string what) => outcome switch
    {
        long hlc => hlc,
        StorageFailure failure => throw new DefectException(what + ": " + failure.Detail),
    };

    private static PendingBatch? FindBatch(NodeState from, long seq)
    {
        for (var i = 0; i < from.Pending.Count; i++)
        {
            if (from.Pending[i].FirstSeq == seq)
            {
                return from.Pending[i];
            }
        }

        for (var i = from.Delivered.Count - 1; i >= 0; i--)
        {
            if (from.Delivered[i].FirstSeq == seq)
            {
                return from.Delivered[i];
            }
        }

        return null;
    }

    private NodeState NodeByName(string name)
    {
        if (string.Equals(name, "nodeA", StringComparison.Ordinal))
        {
            return _a;
        }

        if (string.Equals(name, "nodeB", StringComparison.Ordinal))
        {
            return _b;
        }

        throw new DefectException("unknown replication node '" + name + "'");
    }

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
        await _a.Engine.DisposeAsync().ConfigureAwait(false);
        await _b.Engine.DisposeAsync().ConfigureAwait(false);
        await EngineHelpers.DeleteDirectoryAsync(_a.Directory).ConfigureAwait(false);
        await EngineHelpers.DeleteDirectoryAsync(_b.Directory).ConfigureAwait(false);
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
