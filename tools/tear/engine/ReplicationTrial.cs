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
    private readonly Dictionary<string, Winner> _winners = new(StringComparer.Ordinal);
    private bool _closed;

    private ReplicationTrial(NodeState a, NodeState b, string rootDirectory, bool bug)
    {
        _a = a;
        _b = b;
        _rootDirectory = rootDirectory;
        Bug = bug;
    }

    public string Id => "replication-convergence";

    public int MaxConcurrency => 1;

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

        public List<OpLogEntry> Pending { get; } = [];

        public List<OpLogEntry> Delivered { get; } = [];

        public long RestoreEpoch { get; set; }

        public long OriginHlc { get; set; }

        public long LastHlc { get; set; }

        public bool RetiredDeletes { get; set; }

        public LiveWatch Live { get; } = new(LiveWatch.ItemQueries);
    }

    private sealed record Winner(long Hlc, string Origin, string? Document);

    private sealed record ReplicaState(string Documents, long HlcA, long HlcB);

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
            var setup = await ReadLogAsync(engineA, 0).ConfigureAwait(false);
            if (setup.Entries.Count != 1 || setup.Entries[0].Kind != OpLogKinds.CollectionCreate)
            {
                throw new AssertFailureException("replication-setup", "Expected a collection create in the initial log");
            }

            await ApplyBatchAsync(engineB, setup.Entries, setup.RestoreEpoch, nodeA.Name).ConfigureAwait(false);
            nodeA.CaptureCursor = setup.LastSeq;
            nodeA.OriginHlc = setup.Entries[0].Hlc;
            nodeA.RestoreEpoch = setup.RestoreEpoch;
            var pullB = await ReadLogAsync(engineB, 0).ConfigureAwait(false);
            nodeB.CaptureCursor = pullB.LastSeq;
            nodeB.RestoreEpoch = pullB.RestoreEpoch;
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
        var docsA = await EngineHelpers.QueryItemsAsync(_a.Engine).ConfigureAwait(false);
        var docsB = await EngineHelpers.QueryItemsAsync(_b.Engine).ConfigureAwait(false);
        var choices = new JsonArray();
        AddNodeChoices(choices, _a, docsA);
        AddNodeChoices(choices, _b, docsB);
        AddDeliverChoices(choices, _a, _b);
        AddDeliverChoices(choices, _b, _a);
        choices.Add(Choice(new JsonObject { ["op"] = "sync" }, weight: 2));
        foreach (var deletes in new[] { false, true })
        {
            choices.Add(Choice(new JsonObject { ["op"] = "compact", ["node"] = "nodeA", ["deletes"] = deletes }, weight: 1));
            choices.Add(Choice(new JsonObject { ["op"] = "compact", ["node"] = "nodeB", ["deletes"] = deletes }, weight: 1));
        }

        return EngineHelpers.ToElement(new JsonObject { ["choices"] = choices });
    }

    public async Task<JsonElement> ActAsync(JsonElement action)
    {
        var op = ReadString(action, "op");
        var nodeName = ReadString(action, "node");
        var id = ReadString(action, "id");
        var result = op switch
        {
            "create" or "patch" or "delete" => await WriteOnNodeAsync(NodeByName(nodeName), op, id, action).ConfigureAwait(false),
            "advance" => AdvanceNode(nodeName, action),
            "deliver" => await DeliverActionAsync(action).ConfigureAwait(false),
            "sync" => await SyncActionAsync().ConfigureAwait(false),
            "compact" => await CompactActionAsync(nodeName, action.TryGetProperty("deletes", out var deletes) && deletes.GetBoolean()).ConfigureAwait(false),
            _ => throw new DefectException("unknown replication action op '" + op + "'"),
        };
        AssertHlcMonotonic();
        _ = await _a.Live.RefreshAsync(_a.Engine).ConfigureAwait(false);
        _ = await _b.Live.RefreshAsync(_b.Engine).ConfigureAwait(false);
        if (_a.Pending.Count == 0 && _b.Pending.Count == 0)
        {
            await AssertConvergedAsync().ConfigureAwait(false);
        }

        return EngineHelpers.ToElement(result);
    }

    public async Task<JsonElement[]> ActRoundAsync(IReadOnlyList<JsonElement> actions)
    {
        if (actions.Count != 1)
        {
            throw new ProtocolErrorException("host doesn't support concurrent rounds", null);
        }

        return [await ActAsync(actions[0]).ConfigureAwait(false)];
    }

    public async Task<JsonElement> SettleAsync()
    {
        var liveA = await EngineHelpers.LiveSnapshotAsync(_a.Engine).ConfigureAwait(false);
        var liveB = await EngineHelpers.LiveSnapshotAsync(_b.Engine).ConfigureAwait(false);
        var result = new JsonObject
        {
            ["nodeA"] = EngineHelpers.SnapshotJson(liveA),
            ["nodeB"] = EngineHelpers.SnapshotJson(liveB),
            ["pendingA"] = _a.Pending.Count,
            ["pendingB"] = _b.Pending.Count,
        };
        return EngineHelpers.ToElement(result);
    }

    public async Task CheckAsync()
    {
        AssertHlcMonotonic();
        await AssertConvergedAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync() => await DisposeCoreAsync().ConfigureAwait(false);

    private void AddNodeChoices(JsonArray choices, NodeState node, IReadOnlyList<StoredDocument> docs)
    {
        var byId = docs.ToDictionary(static doc => doc.Id, StringComparer.Ordinal);

        foreach (var id in EngineHelpers.Pool)
        {
            var count = Counter(node.Name, id);
            if (!byId.TryGetValue(id, out var current))
            {
                var doc = EngineHelpers.MakeDoc(id, count);
                doc["title"] = $"{node.Name}-{id}-{count}";
                choices.Add(Choice(new JsonObject
                {
                    ["op"] = "create",
                    ["node"] = node.Name,
                    ["id"] = id,
                    ["doc"] = doc,
                }, weight: 2));
                continue;
            }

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
        foreach (var entry in from.Pending.Take(6))
        {
            AddDelivery(entry, 3);
        }

        if (from.Delivered.Count > 0)
        {
            AddDelivery(from.Delivered[^1], 1);
            if (from.Delivered.Count > 1)
            {
                AddDelivery(from.Delivered[0], 1);
            }
        }

        void AddDelivery(OpLogEntry entry, int weight) =>
            choices.Add(Choice(new JsonObject
            {
                ["op"] = "deliver",
                ["from"] = from.Name,
                ["to"] = to.Name,
                ["seq"] = entry.Seq,
            }, weight));
    }

    private async Task<JsonObject> WriteOnNodeAsync(NodeState node, string op, string id, JsonElement action)
    {
        StoredDocument? stored = null;
        string kind;
        switch (op)
        {
            case "create":
            {
                kind = OpLogKinds.DocumentInsert;
                var payload = EngineHelpers.ParseElement(action.GetProperty("doc").GetRawText());
                var outcome = await node.Engine.InsertDocumentAsync(EngineHelpers.DatabaseKey, EngineHelpers.CollectionName, payload, id).ConfigureAwait(false);
                stored = EngineHelpers.RequireStored(outcome, "create " + id + " on " + node.Name);
                break;
            }

            case "patch":
            {
                kind = OpLogKinds.DocumentUpdate;
                var payload = EngineHelpers.ParseElement(action.GetProperty("doc").GetRawText());
                var outcome = await node.Engine.UpdateDocumentAsync(EngineHelpers.DatabaseKey, EngineHelpers.CollectionName, id, payload, partial: true).ConfigureAwait(false);
                stored = EngineHelpers.RequireStored(outcome, "patch " + id + " on " + node.Name);
                break;
            }

            case "delete":
            {
                kind = OpLogKinds.DocumentDelete;
                var outcome = await node.Engine.DeleteDocumentAsync(EngineHelpers.DatabaseKey, EngineHelpers.CollectionName, id).ConfigureAwait(false);
                _ = EngineHelpers.RequireDeleted(outcome, "delete " + id + " on " + node.Name);
                break;
            }

            default:
                throw new DefectException("unknown write op '" + op + "'");
        }

        var entry = await CaptureWriteAsync(node, id, kind).ConfigureAwait(false);
        if (!_winners.TryGetValue(id, out var winner) || entry.Hlc > winner.Hlc
            || (entry.Hlc == winner.Hlc && string.CompareOrdinal(node.Name, winner.Origin) > 0))
        {
            _winners[id] = new Winner(entry.Hlc, node.Name, stored is null ? null : EngineHelpers.CanonicalDoc(stored));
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
        var entry = from.Pending.Concat(from.Delivered).FirstOrDefault(item => item.Seq == seq);
        if (entry is null || from == to)
        {
            throw new DefectException($"Unknown delivery {from.Name} -> {to.Name} at {seq}");
        }

        var result = await DeliverAsync(from, to, entry).ConfigureAwait(false);
        return new JsonObject
        {
            ["op"] = "deliver",
            ["from"] = from.Name,
            ["to"] = to.Name,
            ["seq"] = seq,
            ["delivered"] = 1,
            ["applied"] = result.AppliedCount,
            ["duplicate"] = result.DuplicateCount,
            ["superseded"] = result.SupersededCount,
            ["deferred"] = result.DeferredCount,
            ["parked"] = result.ParkedCount,
        };
    }

    private async Task<JsonObject> SyncActionAsync()
    {
        var total = _a.Pending.Count + _b.Pending.Count;
        var applied = 0;
        foreach (var from in new[] { _a, _b })
        {
            var to = Peer(from);
            foreach (var entry in from.Pending.ToArray())
            {
                applied += (await DeliverAsync(from, to, entry).ConfigureAwait(false)).AppliedCount;
            }
        }

        if (_a.Pending.Count != 0 || _b.Pending.Count != 0)
        {
            throw new AssertFailureException("replication-sync", "Sync left pending deliveries");
        }

        return new JsonObject
        {
            ["op"] = "sync",
            ["delivered"] = total,
            ["applied"] = applied,
        };
    }

    private NodeState Peer(NodeState node) => node == _a ? _b : _a;

    private async Task<ApplyRemoteBatchResult> DeliverAsync(NodeState from, NodeState to, OpLogEntry entry)
    {
        var replay = from.Delivered.Contains(entry);
        var before = replay ? await ReadStateAsync(to.Engine).ConfigureAwait(false) : null;
        var log = replay ? await ReadLogAsync(to.Engine, 0).ConfigureAwait(false) : null;
        var result = await SendAsync(from, to.Engine, [entry]).ConfigureAwait(false);
        if (log is not null)
        {
            var after = await ReadStateAsync(to.Engine).ConfigureAwait(false);
            var retained = log.Entries.Any(e => e.OpId == entry.OpId);
            var tail = await ReadLogAsync(to.Engine, log.LastSeq).ConfigureAwait(false);
            var logged = tail.LastSeq != log.LastSeq && (retained || !to.RetiredDeletes || tail.Entries.Any(e => e.OpId != entry.OpId));
            if (result.AppliedCount != 0 || result.DuplicateCount != (retained ? 1 : 0) || logged || before != after)
            {
                throw new AssertFailureException("replication-idempotence",
                    $"Replay of {from.Name}/{entry.Seq} on {to.Name}, retained={retained}, seq={log.LastSeq}->{tail.LastSeq}, result={result}", before?.ToString(), after.ToString());
            }
        }
        else
        {
            from.Pending.Remove(entry);
            from.Delivered.Add(entry);
        }

        if (!Bug || entry.Kind != OpLogKinds.DocumentDelete)
        {
            await AssertBookmarkAsync(to, entry, reached: true).ConfigureAwait(false);
        }

        if (from.Pending.Count > 0)
        {
            var cursor = RequirePosition(await to.Engine.GetPeerCursorAsync(EngineHelpers.DatabaseKey, from.Name).ConfigureAwait(false));
            if (cursor >= from.Pending[0].Seq)
            {
                throw new AssertFailureException("replication-cursor",
                    $"{to.Name} acknowledged {from.Name}/{cursor} across missing {from.Pending[0].Seq}");
            }

            var missing = from.Pending[0];
            if (entry.Seq > missing.Seq && entry.DocId != missing.DocId && !to.RetiredDeletes)
            {
                await AssertBookmarkAsync(to, missing, reached: false).ConfigureAwait(false);
            }
        }

        return result;
    }

    private static async Task AssertBookmarkAsync(NodeState node, OpLogEntry entry, bool reached)
    {
        var bookmark = new CausalBookmark(entry.OriginNode, entry.Seq, entry.Hlc);
        var outcome = await node.Engine.HasReachedBookmarkAsync(EngineHelpers.DatabaseKey, bookmark).ConfigureAwait(false);
        var observed = outcome switch
        {
            bool value => value,
            StorageFailure failure => throw new DefectException("check bookmark: " + failure.Detail),
        };
        if (observed != reached)
        {
            throw new AssertFailureException("replication-bookmark",
                $"{node.Name} reported reached={observed} for {entry.DocId} at {bookmark.Format()}", reached.ToString(), observed.ToString());
        }
    }

    private async Task<ApplyRemoteBatchResult> SendAsync(NodeState from, DocumentEngine to, List<OpLogEntry> entries)
    {
        if (Bug)
        {
            entries = entries.Where(static e => e.Kind != OpLogKinds.DocumentDelete).ToList();
        }

        var upto = entries.Count == 0 ? 0 : entries.Max(static e => e.Seq);
        var skipped = await from.Engine.ReadForeignOpsAsync(EngineHelpers.DatabaseKey, 0, upto, 4096).ConfigureAwait(false) switch
        {
            IReadOnlyList<OpLogSkip> found => found,
            StorageFailure failure => throw new DefectException("read foreign ops: " + failure.Detail),
        };
        return await ApplyBatchAsync(to, entries, from.RestoreEpoch, from.Name, skipped).ConfigureAwait(false);
    }

    private static async Task<ApplyRemoteBatchResult> ApplyBatchAsync(
        DocumentEngine target,
        IReadOnlyList<OpLogEntry> entries,
        long restoreEpoch,
        string sourcePeer,
        IReadOnlyList<OpLogSkip>? skipped = null)
    {
        var outcome = await target.ApplyRemoteBatchAsync(
            EngineHelpers.DatabaseKey, entries, restoreEpoch, sourcePeer, PeerCursorAdvance.WhenContiguous, skipped).ConfigureAwait(false);
        var result = outcome switch
        {
            ApplyRemoteBatchResult batch => batch,
            ApplyRemoteBatchPartial partial => throw new DefectException("apply remote batch partial: " + partial.Failure.Detail),
            StorageFailure failure => throw new DefectException("apply remote batch: " + failure.Detail),
        };
        var lastSeq = entries.Count == 0 ? 0 : entries[^1].Seq;
        if (result.AppliedCount + result.DuplicateCount + result.SupersededCount != entries.Count
            || result.DeferredCount != 0 || result.ParkedCount != 0 || result.StallReason is not null
            || result.LastProcessedSourceSeq != lastSeq)
        {
            throw new AssertFailureException("replication-delivery",
                $"{sourcePeer} -> {target.NodeId} expected {entries.Count} completed through {lastSeq}, got {result}");
        }

        return result;
    }

    private static async Task<OpLogEntry> CaptureWriteAsync(NodeState node, string id, string kind)
    {
        var batch = await ReadLogAsync(node.Engine, node.CaptureCursor).ConfigureAwait(false);
        var local = batch.Entries.Where(e => e.OriginNode == node.Name).ToArray();
        if (local.Length != 1 || local[0].DocId != id || local[0].Collection != EngineHelpers.CollectionName
            || local[0].Kind != kind || local[0].Hlc <= node.OriginHlc
            || batch.RestoreEpoch != node.RestoreEpoch)
        {
            throw new AssertFailureException("replication-capture", $"Expected one new local operation for {node.Name}/{id} after {node.CaptureCursor}");
        }

        node.Pending.Add(local[0]);
        node.CaptureCursor = batch.LastSeq;
        node.OriginHlc = local[0].Hlc;
        return local[0];
    }

    private static async Task<OpLogBatch> ReadLogAsync(DocumentEngine engine, long afterSeq)
    {
        List<OpLogEntry>? entries = null;
        while (true)
        {
            var page = await PullPageAsync(engine, afterSeq).ConfigureAwait(false);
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

            if (page.Entries.Count == 0 || page.Entries[^1].Seq <= afterSeq)
            {
                throw new AssertFailureException("replication-capture", $"Log stalled on {engine.NodeId} at {afterSeq}");
            }

            afterSeq = page.Entries[^1].Seq;
        }
    }

    private static async Task<OpLogBatch> PullPageAsync(DocumentEngine engine, long afterSeq)
    {
        var outcome = await engine.PullLocalOpLogBatchAsync(EngineHelpers.DatabaseKey, afterSeq, 50, 10_000_000).ConfigureAwait(false);
        return outcome switch
        {
            OpLogBatch batch => batch,
            DatabaseNotLocal => throw new AssertFailureException("replication-capture", $"Database absent on {engine.NodeId}"),
            StorageFailure failure => throw new DefectException("pull op-log: " + failure.Detail),
        };
    }

    private async Task<JsonObject> CompactActionAsync(string nodeName, bool deletes)
    {
        var node = NodeByName(nodeName);
        var peer = Peer(node);
        var before = await ReadStateAsync(node.Engine).ConfigureAwait(false);
        var log = await ReadLogAsync(node.Engine, 0).ConfigureAwait(false);
        var acknowledged = node.Pending.Count == 0 ? log.LastSeq : node.Pending[0].Seq - 1;
        var plan = new OpLogCompactionPlan(
            log.RestoreEpoch,
            [new OpLogPeerHold(peer.Name, acknowledged)],
            node.Clock.Now.AddDays(1),
            DeletedCutoff: node.Clock.Now.AddDays(deletes ? 1 : -30),
            ScannedThrough: 0,
            BatchSize: 100,
            MaxBatches: 10,
            BatchPause: TimeSpan.Zero);
        var outcome = await node.Engine.CompactOpLogAsync(EngineHelpers.DatabaseKey, plan).ConfigureAwait(false);
        var pass = outcome switch
        {
            OpLogCompactionPass value => value,
            OpLogCompactionCold => throw new AssertFailureException("replication-compaction", $"{node.Name} unexpectedly cold"),
            OpLogEpochMoved => throw new AssertFailureException("replication-compaction", $"{node.Name} changed restore epoch"),
            StorageFailure failure => throw new DefectException("compact op-log: " + failure.Detail),
        };
        var after = await ReadStateAsync(node.Engine).ConfigureAwait(false);
        var retained = await ReadLogAsync(node.Engine, 0).ConfigureAwait(false);
        var removed = log.Entries.Except(retained.Entries).ToArray();
        var floor = removed.Length == 0 ? log.CompactedThrough : Math.Max(log.CompactedThrough, removed[^1].Seq);
        if (before != after || retained.LastSeq != log.LastSeq || retained.RestoreEpoch != log.RestoreEpoch
            || pass.Horizon != Math.Min(acknowledged, log.LastSeq - 1) || pass.Removed != removed.Length || pass.Rows != retained.Entries.Count
            || pass.CompactedThrough != floor || retained.CompactedThrough != floor
            || removed.Any(e => e.Seq > pass.Horizon || !(retained.Entries.Any(newer => Dominates(newer, e)) || (deletes && EndsDeleted(log.Entries, e, pass.Horizon))))
            || (!pass.MoreWork && retained.Entries.Any(e => e.Seq <= pass.Horizon
                && ((deletes && EndsDeleted(retained.Entries, e, pass.Horizon)) || retained.Entries.Any(newer => newer.OriginNode == node.Name && Dominates(newer, e))))))
        {
            throw new AssertFailureException("replication-compaction",
                $"{node.Name} hold={acknowledged}, deletes={deletes}, removed={removed.Length}, floor={floor}, pass={pass}", before.ToString(), after.ToString());
        }

        node.RetiredDeletes |= deletes;
        var replay = peer.Delivered.FirstOrDefault(e => removed.Any(old => old.OpId == e.OpId));
        if (replay is not null)
        {
            if (!peer.Pending.Any(e => e.Seq < replay.Seq))
            {
                await PullDeliveredPrefixAsync(peer, node).ConfigureAwait(false);
                await AssertBookmarkAsync(node, replay, reached: true).ConfigureAwait(false);
            }

            await DeliverAsync(peer, node, replay).ConfigureAwait(false);
        }

        return new JsonObject
        {
            ["op"] = "compact",
            ["node"] = node.Name,
            ["removed"] = pass.Removed,
            ["compactedThrough"] = pass.CompactedThrough,
            ["replayed"] = replay?.Seq,
        };
    }

    private static async Task PullDeliveredPrefixAsync(NodeState from, NodeState to)
    {
        var upto = from.Pending.Count == 0 ? long.MaxValue : from.Pending.Min(static e => e.Seq) - 1;
        var prefix = from.Delivered.Where(e => e.Seq <= upto).OrderBy(static e => e.Seq).ToList();
        if (prefix.Count == 0)
        {
            return;
        }

        var outcome = await to.Engine.ApplyRemoteBatchAsync(
            EngineHelpers.DatabaseKey, prefix, from.RestoreEpoch, from.Name, PeerCursorAdvance.ToLastProcessed).ConfigureAwait(false);
        switch (outcome)
        {
            case ApplyRemoteBatchResult:
                break;
            case ApplyRemoteBatchPartial partial:
                throw new DefectException("pull delivered prefix: " + partial.Failure.Detail);
            case StorageFailure failure:
                throw new DefectException("pull delivered prefix: " + failure.Detail);
        }
    }

    private static bool Dominates(OpLogEntry newer, OpLogEntry older) =>
        older.Kind is OpLogKinds.DocumentInsert or OpLogKinds.DocumentUpdate
        && newer.Kind is OpLogKinds.DocumentInsert or OpLogKinds.DocumentUpdate
        && newer.DocId == older.DocId && newer.Epoch == older.Epoch
        && IsLater(newer, older);

    private static bool IsLater(OpLogEntry newer, OpLogEntry older) =>
        newer.Hlc > older.Hlc || (newer.Hlc == older.Hlc && string.CompareOrdinal(newer.OriginNode, older.OriginNode) > 0);

    private static bool EndsDeleted(IReadOnlyList<OpLogEntry> entries, OpLogEntry older, long horizon)
    {
        var last = older;
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i].DocId == older.DocId && IsLater(entries[i], last))
            {
                last = entries[i];
            }
        }

        return last.Kind == OpLogKinds.DocumentDelete && last.Seq <= horizon
            && older.Kind is OpLogKinds.DocumentInsert or OpLogKinds.DocumentUpdate;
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
        var a = await DrainedStateAsync(_a, _b).ConfigureAwait(false);
        var b = await DrainedStateAsync(_b, _a).ConfigureAwait(false);
        var expected = new ReplicaState(
            string.Join(";", _winners.Values.Select(static w => w.Document).OfType<string>().Order(StringComparer.Ordinal)),
            _a.OriginHlc, _b.OriginHlc);
        var context = $"After draining {_a.Pending.Count} from nodeA and {_b.Pending.Count} from nodeB";
        if (a.Documents != expected.Documents || b.Documents != expected.Documents)
        {
            throw new AssertFailureException("replication-convergence", $"{context}, documents differ from expected winners",
                expected.Documents, $"nodeA={a.Documents} nodeB={b.Documents}");
        }

        if (a != expected || b != expected)
        {
            throw new AssertFailureException("replication-versions", $"{context}, origin watermarks differ",
                $"{expected.HlcA}/{expected.HlcB}", $"nodeA={a.HlcA}/{a.HlcB} nodeB={b.HlcA}/{b.HlcB}");
        }
    }

    private async Task<ReplicaState> DrainedStateAsync(NodeState node, NodeState from)
    {
        if (from.Pending.Count == 0)
        {
            return await ReadStateAsync(node.Engine).ConfigureAwait(false);
        }

        var directory = Path.Combine(_rootDirectory, "probe");
        try
        {
            await EngineHelpers.PrepareDirectoryAsync(directory).ConfigureAwait(false);
            await using var probe = new DocumentEngine(directory, new ManualTimeProvider(node.Clock.Now), node.Name, 4);
            var path = probe.ResolveDatabasePath(EngineHelpers.DatabaseKey);
            var exported = await node.Engine.ExportSnapshotAsync(EngineHelpers.DatabaseKey, path, durable: false).ConfigureAwait(false);
            _ = exported switch
            {
                SnapshotExported snapshot => snapshot,
                SnapshotNotFound => throw new AssertFailureException("replication-snapshot", $"Database absent on {node.Name}"),
                StorageFailure failure => throw new DefectException("export snapshot: " + failure.Detail),
            };
            await SendAsync(from, probe, from.Pending).ConfigureAwait(false);
            return await ReadStateAsync(probe).ConfigureAwait(false);
        }
        finally
        {
            await EngineHelpers.DeleteDirectoryAsync(directory).ConfigureAwait(false);
        }
    }

    private static async Task<ReplicaState> ReadStateAsync(DocumentEngine engine)
    {
        var docs = await EngineHelpers.QueryItemsAsync(engine).ConfigureAwait(false);
        var a = await engine.GetOriginMaxHlcAsync(EngineHelpers.DatabaseKey, "nodeA").ConfigureAwait(false);
        var b = await engine.GetOriginMaxHlcAsync(EngineHelpers.DatabaseKey, "nodeB").ConfigureAwait(false);
        return new ReplicaState(string.Join(";", docs.Select(EngineHelpers.CanonicalDoc).Order(StringComparer.Ordinal)),
            RequirePosition(a), RequirePosition(b));
    }

    private static long RequirePosition(PeerCursorOutcome outcome) => outcome switch
    {
        long position => position,
        StorageFailure failure => throw new DefectException("replication position: " + failure.Detail),
    };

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
