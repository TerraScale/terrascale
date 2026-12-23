using System.Text.Json;
using System.Text.Json.Nodes;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;

namespace TerraScale.TearHost;

public sealed partial class ReplicationChaosTrial : ITearTest
{
    private static readonly string[] NodeNames = ["nodeA", "nodeB", "nodeC"];

    private readonly NodeState[] _nodes;
    private readonly Dictionary<string, NodeState> _byName;
    private readonly Dictionary<(string From, string To), LinkState> _links;
    private readonly string _rootDirectory;
    private readonly Dictionary<string, int> _counters = new(StringComparer.Ordinal);
    private bool _closed;

    private ReplicationChaosTrial(
        NodeState[] nodes,
        Dictionary<(string From, string To), LinkState> links,
        string rootDirectory)
    {
        _nodes = nodes;
        _byName = nodes.ToDictionary(static n => n.Name, StringComparer.Ordinal);
        _links = links;
        _rootDirectory = rootDirectory;
    }

    public string Id => "replication-chaos";

    public int MaxConcurrency => 1;

    private sealed class NodeState(string name, DocumentEngine engine, TrialClock clock, string directory)
    {
        public string Name { get; } = name;

        public DocumentEngine Engine { get; } = engine;

        public TrialClock Clock { get; } = clock;

        public string Directory { get; } = directory;

        public long CaptureCursor { get; set; }

        public long RestoreEpoch { get; set; }

        public long OriginHlc { get; set; }

        public long LastHlc { get; set; }

        public bool Partitioned { get; set; }
    }

    private sealed class LinkState
    {
        public List<OpLogEntry> Pending { get; } = [];

        public List<OpLogEntry> Delivered { get; } = [];
    }

    private sealed record ChaosState(
        string Documents,
        string Fields,
        string Indexes,
        long HlcA,
        long HlcB,
        long HlcC);

    public static async Task<ReplicationChaosTrial> OpenAsync(TearRequest request)
    {
        var root = Path.Combine(request.DataDir, "replication-chaos");
        var nodes = new NodeState[NodeNames.Length];
        for (var i = 0; i < NodeNames.Length; i++)
        {
            var name = NodeNames[i];
            var dir = Path.Combine(root, name);
            await EngineHelpers.PrepareDirectoryAsync(dir).ConfigureAwait(false);
            var clock = new TrialClock(request.NowNs);
            var engine = new DocumentEngine(dir, clock.Provider, name, 4);
            nodes[i] = new NodeState(name, engine, clock, dir);
        }

        var links = new Dictionary<(string From, string To), LinkState>();
        foreach (var from in NodeNames)
        {
            foreach (var to in NodeNames)
            {
                if (!string.Equals(from, to, StringComparison.Ordinal))
                {
                    links[(from, to)] = new LinkState();
                }
            }
        }

        var trial = new ReplicationChaosTrial(nodes, links, root);
        try
        {
            await EngineHelpers.CreateItemsCollectionAsync(nodes[0].Engine).ConfigureAwait(false);
            var setup = await ReadLogAsync(nodes[0].Engine, 0).ConfigureAwait(false);
            if (setup.Entries.Count != 1 || setup.Entries[0].Kind != OpLogKinds.CollectionCreate)
            {
                throw new AssertFailureException("chaos-setup", "Expected a collection create in the initial log");
            }

            nodes[0].CaptureCursor = setup.LastSeq;
            nodes[0].OriginHlc = setup.Entries[0].Hlc;
            nodes[0].RestoreEpoch = setup.RestoreEpoch;
            nodes[0].LastHlc = nodes[0].Engine.Clock.Current();

            for (var i = 1; i < nodes.Length; i++)
            {
                await ApplyBatchAsync(nodes[i].Engine, setup.Entries, setup.RestoreEpoch, nodes[0].Name, allowParked: false).ConfigureAwait(false);
                var pull = await ReadLogAsync(nodes[i].Engine, 0).ConfigureAwait(false);
                nodes[i].CaptureCursor = pull.LastSeq;
                nodes[i].RestoreEpoch = pull.RestoreEpoch;
                nodes[i].LastHlc = nodes[i].Engine.Clock.Current();
            }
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
        foreach (var node in _nodes)
        {
            node.Clock.Sync(nowNs);
        }
    }

    public async Task<JsonElement> ChoicesAsync()
    {
        var choices = new JsonArray();
        var partitionedCount = _nodes.Count(static n => n.Partitioned);

        foreach (var node in _nodes)
        {
            var schema = await RequireCollectionAsync(node.Engine).ConfigureAwait(false);
            var docs = await EngineHelpers.QueryItemsAsync(node.Engine).ConfigureAwait(false);
            AddNodeWriteChoices(choices, node, schema, docs);
            AddNodeDdlChoices(choices, node, schema);

            if (node.Partitioned)
            {
                choices.Add(Choice(new JsonObject
                {
                    ["op"] = "heal",
                    ["node"] = node.Name,
                }, weight: 3));
            }
            else if (partitionedCount < 2)
            {
                choices.Add(Choice(new JsonObject
                {
                    ["op"] = "partition",
                    ["node"] = node.Name,
                }, weight: 2));
            }

            foreach (var deletes in new[] { false, true })
            {
                choices.Add(Choice(new JsonObject
                {
                    ["op"] = "compact",
                    ["node"] = node.Name,
                    ["deletes"] = deletes,
                }, weight: 1));
            }

            choices.Add(Choice(new JsonObject
            {
                ["op"] = "advance",
                ["node"] = node.Name,
                ["ms"] = 15,
            }, weight: 1));
        }

        foreach (var ((fromName, toName), link) in _links)
        {
            var from = _byName[fromName];
            var to = _byName[toName];
            if (from.Partitioned || to.Partitioned)
            {
                continue;
            }

            foreach (var entry in link.Pending.Take(6))
            {
                choices.Add(Choice(new JsonObject
                {
                    ["op"] = "deliver",
                    ["from"] = fromName,
                    ["to"] = toName,
                    ["seq"] = entry.Seq,
                }, weight: 3));
            }

            if (link.Delivered.Count > 0)
            {
                choices.Add(Choice(new JsonObject
                {
                    ["op"] = "deliver",
                    ["from"] = fromName,
                    ["to"] = toName,
                    ["seq"] = link.Delivered[^1].Seq,
                }, weight: 1));
                if (link.Delivered.Count > 1)
                {
                    choices.Add(Choice(new JsonObject
                    {
                        ["op"] = "deliver",
                        ["from"] = fromName,
                        ["to"] = toName,
                        ["seq"] = link.Delivered[0].Seq,
                    }, weight: 1));
                }
            }
        }

        choices.Add(Choice(new JsonObject { ["op"] = "sync" }, weight: 2));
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
            "add-field" => await AddFieldActionAsync(NodeByName(nodeName), ReadString(action, "field")).ConfigureAwait(false),
            "create-index" => await CreateIndexActionAsync(NodeByName(nodeName), ReadString(action, "index")).ConfigureAwait(false),
            "drop-index" => await DropIndexActionAsync(NodeByName(nodeName), ReadString(action, "index")).ConfigureAwait(false),
            "partition" => SetPartition(NodeByName(nodeName), partitioned: true),
            "heal" => SetPartition(NodeByName(nodeName), partitioned: false),
            "advance" => AdvanceNode(NodeByName(nodeName), action),
            "deliver" => await DeliverActionAsync(action).ConfigureAwait(false),
            "sync" => await SyncActionAsync().ConfigureAwait(false),
            "compact" => await CompactActionAsync(NodeByName(nodeName), action.TryGetProperty("deletes", out var deletes) && deletes.GetBoolean()).ConfigureAwait(false),
            _ => throw new DefectException("unknown replication-chaos op '" + op + "'"),
        };

        AssertHlcMonotonic();
        if (TotalPending() == 0)
        {
            await DrainAllNodesAsync().ConfigureAwait(false);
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
        var result = new JsonObject
        {
            ["pendingTotal"] = TotalPending(),
        };
        foreach (var node in _nodes)
        {
            var live = await EngineHelpers.LiveSnapshotAsync(node.Engine).ConfigureAwait(false);
            var json = EngineHelpers.SnapshotJson(live);
            json["partitioned"] = node.Partitioned;
            result[node.Name] = json;
        }

        return EngineHelpers.ToElement(result);
    }

    public async Task CheckAsync()
    {
        AssertHlcMonotonic();
        await AssertConvergedAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync() => await DisposeCoreAsync().ConfigureAwait(false);

    private void AddNodeWriteChoices(JsonArray choices, NodeState node, CollectionDefinition schema, IReadOnlyList<StoredDocument> docs)
    {
        var hasTag = schema.Fields.Any(static f => string.Equals(f.Name, "tag", StringComparison.Ordinal));
        var hasPriority = schema.Fields.Any(static f => string.Equals(f.Name, "priority", StringComparison.Ordinal));
        var byId = docs.ToDictionary(static d => d.Id, StringComparer.Ordinal);

        foreach (var id in EngineHelpers.Pool)
        {
            var count = Counter(node.Name, id);
            if (!byId.TryGetValue(id, out var current))
            {
                var doc = EngineHelpers.MakeDoc(id, count);
                doc["title"] = $"{node.Name}-{id}-{count}";
                if (hasTag)
                {
                    doc["tag"] = $"tag-{node.Name}-{count % 3}";
                }

                if (hasPriority)
                {
                    doc["priority"] = count % 5;
                }

                choices.Add(Choice(new JsonObject
                {
                    ["op"] = "create",
                    ["node"] = node.Name,
                    ["id"] = id,
                    ["doc"] = doc,
                }, weight: 2));
                continue;
            }

            var score = current.Data.TryGetValue("score", out var scoreEl) && scoreEl.ValueKind == JsonValueKind.Number
                ? scoreEl.GetInt32()
                : 0;
            var patch = new JsonObject
            {
                ["score"] = (score + 1) % 4,
                ["flag"] = (count % 2) == 0,
            };
            if (hasTag)
            {
                patch["tag"] = $"t-{node.Name}-{count}";
            }

            if (hasPriority)
            {
                patch["priority"] = (count + 2) % 6;
            }

            choices.Add(Choice(new JsonObject
            {
                ["op"] = "patch",
                ["node"] = node.Name,
                ["id"] = id,
                ["doc"] = patch,
            }, weight: 2));
            choices.Add(Choice(new JsonObject
            {
                ["op"] = "delete",
                ["node"] = node.Name,
                ["id"] = id,
            }, weight: 1));
        }
    }

    private static void AddNodeDdlChoices(JsonArray choices, NodeState node, CollectionDefinition schema)
    {
        var hasTag = schema.Fields.Any(static f => string.Equals(f.Name, "tag", StringComparison.Ordinal));
        var hasPriority = schema.Fields.Any(static f => string.Equals(f.Name, "priority", StringComparison.Ordinal));
        var indexNames = schema.Indexes.Select(static i => i.Name).ToHashSet(StringComparer.Ordinal);

        if (!hasTag)
        {
            choices.Add(Choice(new JsonObject
            {
                ["op"] = "add-field",
                ["node"] = node.Name,
                ["field"] = "tag",
            }, weight: 2));
        }

        if (!hasPriority)
        {
            choices.Add(Choice(new JsonObject
            {
                ["op"] = "add-field",
                ["node"] = node.Name,
                ["field"] = "priority",
            }, weight: 2));
        }

        if (!indexNames.Contains("idx_score"))
        {
            choices.Add(Choice(new JsonObject
            {
                ["op"] = "create-index",
                ["node"] = node.Name,
                ["index"] = "idx_score",
            }, weight: 2));
        }
        else
        {
            choices.Add(Choice(new JsonObject
            {
                ["op"] = "drop-index",
                ["node"] = node.Name,
                ["index"] = "idx_score",
            }, weight: 1));
        }

        if (!indexNames.Contains("idx_flag_score"))
        {
            choices.Add(Choice(new JsonObject
            {
                ["op"] = "create-index",
                ["node"] = node.Name,
                ["index"] = "idx_flag_score",
            }, weight: 2));
        }
        else
        {
            choices.Add(Choice(new JsonObject
            {
                ["op"] = "drop-index",
                ["node"] = node.Name,
                ["index"] = "idx_flag_score",
            }, weight: 1));
        }

        if (hasTag && !indexNames.Contains("idx_tag"))
        {
            choices.Add(Choice(new JsonObject
            {
                ["op"] = "create-index",
                ["node"] = node.Name,
                ["index"] = "idx_tag",
            }, weight: 2));
        }
        else if (indexNames.Contains("idx_tag"))
        {
            choices.Add(Choice(new JsonObject
            {
                ["op"] = "drop-index",
                ["node"] = node.Name,
                ["index"] = "idx_tag",
            }, weight: 1));
        }
    }

    private async Task<JsonObject> WriteOnNodeAsync(NodeState node, string op, string id, JsonElement action)
    {
        string kind;
        switch (op)
        {
            case "create":
            {
                kind = OpLogKinds.DocumentInsert;
                var payload = EngineHelpers.ParseElement(action.GetProperty("doc").GetRawText());
                var outcome = await node.Engine.InsertDocumentAsync(EngineHelpers.DatabaseKey, EngineHelpers.CollectionName, payload, id).ConfigureAwait(false);
                _ = EngineHelpers.RequireStored(outcome, $"create {id} on {node.Name}");
                break;
            }

            case "patch":
            {
                kind = OpLogKinds.DocumentUpdate;
                var payload = EngineHelpers.ParseElement(action.GetProperty("doc").GetRawText());
                var outcome = await node.Engine.UpdateDocumentAsync(EngineHelpers.DatabaseKey, EngineHelpers.CollectionName, id, payload, partial: true).ConfigureAwait(false);
                _ = EngineHelpers.RequireStored(outcome, $"patch {id} on {node.Name}");
                break;
            }

            case "delete":
            {
                kind = OpLogKinds.DocumentDelete;
                var outcome = await node.Engine.DeleteDocumentAsync(EngineHelpers.DatabaseKey, EngineHelpers.CollectionName, id).ConfigureAwait(false);
                _ = EngineHelpers.RequireDeleted(outcome, $"delete {id} on {node.Name}");
                break;
            }

            default:
                throw new DefectException("unknown write op '" + op + "'");
        }

        await CaptureLocalOpAsync(node, kind, id).ConfigureAwait(false);
        Bump(node.Name, id);
        return new JsonObject
        {
            ["op"] = op,
            ["node"] = node.Name,
            ["id"] = id,
        };
    }

    private async Task<JsonObject> AddFieldActionAsync(NodeState node, string fieldName)
    {
        var field = fieldName switch
        {
            "tag" => new FieldDefinition("tag", FieldType.Text, Required: false, MaxLength: 64),
            "priority" => new FieldDefinition("priority", FieldType.Whole, Required: false),
            _ => throw new DefectException("unknown ddl field '" + fieldName + "'"),
        };

        var outcome = await node.Engine.AddFieldAsync(EngineHelpers.DatabaseKey, EngineHelpers.CollectionName, field).ConfigureAwait(false);
        _ = outcome switch
        {
            CollectionDefinition def => def,
            CollectionNotFound m => throw new AssertFailureException("chaos-ddl", $"add-field {fieldName} on {node.Name}: missing collection '{m.Name}'"),
            EngineValidationFailure v => throw new AssertFailureException("chaos-ddl", $"add-field {fieldName} on {node.Name}: {v.Message}"),
            UniqueConstraintFailure u => throw new AssertFailureException("chaos-ddl", $"add-field {fieldName} on {node.Name}: {u.Detail}"),
            ForeignKeyFailure fk => throw new AssertFailureException("chaos-ddl", $"add-field {fieldName} on {node.Name}: {fk.Detail}"),
            StorageFailure f => throw new DefectException($"add-field {fieldName} on {node.Name}: {f.Detail}"),
        };

        await CaptureLocalOpAsync(node, OpLogKinds.CollectionAddField, null).ConfigureAwait(false);
        return new JsonObject
        {
            ["op"] = "add-field",
            ["node"] = node.Name,
            ["field"] = fieldName,
        };
    }

    private async Task<JsonObject> CreateIndexActionAsync(NodeState node, string indexName)
    {
        var request = indexName switch
        {
            "idx_score" => new CreateIndexRequest("idx_score", ["score"], Unique: false),
            "idx_flag_score" => new CreateIndexRequest("idx_flag_score", ["flag", "score"], Unique: false),
            "idx_tag" => new CreateIndexRequest("idx_tag", ["tag"], Unique: false),
            _ => throw new DefectException("unknown ddl index '" + indexName + "'"),
        };

        var outcome = await node.Engine.CreateIndexAsync(EngineHelpers.DatabaseKey, EngineHelpers.CollectionName, request).ConfigureAwait(false);
        _ = outcome switch
        {
            CollectionDefinition def => def,
            CollectionNotFound m => throw new AssertFailureException("chaos-ddl", $"create-index {indexName} on {node.Name}: missing collection '{m.Name}'"),
            EngineValidationFailure v => throw new AssertFailureException("chaos-ddl", $"create-index {indexName} on {node.Name}: {v.Message}"),
            UniqueConstraintFailure u => throw new AssertFailureException("chaos-ddl", $"create-index {indexName} on {node.Name}: {u.Detail}"),
            ForeignKeyFailure fk => throw new AssertFailureException("chaos-ddl", $"create-index {indexName} on {node.Name}: {fk.Detail}"),
            StorageFailure f => throw new DefectException($"create-index {indexName} on {node.Name}: {f.Detail}"),
        };

        await CaptureLocalOpAsync(node, OpLogKinds.IndexCreate, null).ConfigureAwait(false);
        return new JsonObject
        {
            ["op"] = "create-index",
            ["node"] = node.Name,
            ["index"] = indexName,
        };
    }

    private async Task<JsonObject> DropIndexActionAsync(NodeState node, string indexName)
    {
        var outcome = await node.Engine.DropIndexAsync(EngineHelpers.DatabaseKey, EngineHelpers.CollectionName, indexName).ConfigureAwait(false);
        _ = outcome switch
        {
            IndexDeleted deleted => deleted,
            CollectionNotFound m => throw new AssertFailureException("chaos-ddl", $"drop-index {indexName} on {node.Name}: missing collection '{m.Name}'"),
            IndexNotFound m => throw new AssertFailureException("chaos-ddl", $"drop-index {indexName} on {node.Name}: missing index '{m.Name}'"),
            EngineValidationFailure v => throw new AssertFailureException("chaos-ddl", $"drop-index {indexName} on {node.Name}: {v.Message}"),
            StorageFailure f => throw new DefectException($"drop-index {indexName} on {node.Name}: {f.Detail}"),
        };

        await CaptureLocalOpAsync(node, OpLogKinds.IndexDrop, null).ConfigureAwait(false);
        return new JsonObject
        {
            ["op"] = "drop-index",
            ["node"] = node.Name,
            ["index"] = indexName,
        };
    }

    private static JsonObject SetPartition(NodeState node, bool partitioned)
    {
        node.Partitioned = partitioned;
        return new JsonObject
        {
            ["op"] = partitioned ? "partition" : "heal",
            ["node"] = node.Name,
        };
    }

    private static JsonObject AdvanceNode(NodeState node, JsonElement action)
    {
        var ms = action.TryGetProperty("ms", out var msEl) && msEl.TryGetInt64(out var val) ? val : 15;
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
        var seq = action.TryGetProperty("seq", out var seqEl) && seqEl.TryGetInt64(out var seqVal) ? seqVal : -1;
        var link = _links[(from.Name, to.Name)];
        var entry = link.Pending.Concat(link.Delivered).FirstOrDefault(item => item.Seq == seq);
        if (entry is null)
        {
            throw new DefectException($"Unknown delivery {from.Name} -> {to.Name} at {seq}");
        }

        var result = await DeliverEntryAsync(from, to, link, entry).ConfigureAwait(false);
        return new JsonObject
        {
            ["op"] = "deliver",
            ["from"] = from.Name,
            ["to"] = to.Name,
            ["seq"] = seq,
            ["applied"] = result.AppliedCount,
            ["duplicate"] = result.DuplicateCount,
            ["superseded"] = result.SupersededCount,
            ["deferred"] = result.DeferredCount,
            ["parked"] = result.ParkedCount,
        };
    }

    private async Task<JsonObject> SyncActionAsync()
    {
        foreach (var node in _nodes)
        {
            node.Partitioned = false;
        }

        var delivered = 0;
        var applied = 0;
        foreach (var ((fromName, toName), link) in _links)
        {
            var from = _byName[fromName];
            var to = _byName[toName];
            foreach (var entry in link.Pending.ToArray())
            {
                var res = await DeliverEntryAsync(from, to, link, entry).ConfigureAwait(false);
                delivered++;
                applied += res.AppliedCount;
            }
        }

        await DrainAllNodesAsync().ConfigureAwait(false);
        return new JsonObject
        {
            ["op"] = "sync",
            ["delivered"] = delivered,
            ["applied"] = applied,
        };
    }

    private async Task<JsonObject> CompactActionAsync(NodeState node, bool deletes)
    {
        var before = await ReadStateAsync(node.Engine).ConfigureAwait(false);
        var log = await ReadLogAsync(node.Engine, 0).ConfigureAwait(false);
        var holds = new List<OpLogPeerHold>();
        foreach (var peer in _nodes)
        {
            if (peer == node)
            {
                continue;
            }

            var link = _links[(node.Name, peer.Name)];
            var acknowledged = link.Pending.Count == 0 ? log.LastSeq : link.Pending[0].Seq - 1;
            holds.Add(new OpLogPeerHold(peer.Name, acknowledged));
        }

        var plan = new OpLogCompactionPlan(
            log.RestoreEpoch,
            holds,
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
            OpLogCompactionCold => throw new AssertFailureException("chaos-compaction", $"{node.Name} unexpectedly cold"),
            OpLogEpochMoved => throw new AssertFailureException("chaos-compaction", $"{node.Name} changed restore epoch"),
            StorageFailure failure => throw new DefectException("compact op-log: " + failure.Detail),
        };

        var after = await ReadStateAsync(node.Engine).ConfigureAwait(false);
        var retained = await ReadLogAsync(node.Engine, 0).ConfigureAwait(false);
        if (before != after || retained.LastSeq != log.LastSeq || retained.RestoreEpoch != log.RestoreEpoch)
        {
            throw new AssertFailureException("chaos-compaction", $"{node.Name} state drifted across compaction");
        }

        return new JsonObject
        {
            ["op"] = "compact",
            ["node"] = node.Name,
            ["removed"] = pass.Removed,
            ["compactedThrough"] = pass.CompactedThrough,
        };
    }

    private static async Task<ApplyRemoteBatchResult> DeliverEntryAsync(NodeState from, NodeState to, LinkState link, OpLogEntry entry)
    {
        var replay = link.Delivered.Contains(entry);
        var before = replay ? await ReadStateAsync(to.Engine).ConfigureAwait(false) : null;
        var result = await ApplyBatchAsync(to.Engine, [entry], from.RestoreEpoch, from.Name, allowParked: true).ConfigureAwait(false);
        await DrainNodeAsync(to.Engine).ConfigureAwait(false);
        if (replay)
        {
            var after = await ReadStateAsync(to.Engine).ConfigureAwait(false);
            if (result.AppliedCount != 0 || before != after)
            {
                throw new AssertFailureException("chaos-idempotence", $"replay of {from.Name}/{entry.Seq} mutated {to.Name}: result={result}");
            }
        }
        else
        {
            link.Pending.Remove(entry);
            if (result.ParkedCount == 0)
            {
                link.Delivered.Add(entry);
            }
        }

        return result;
    }

    private async Task CaptureLocalOpAsync(NodeState node, string expectedKind, string? expectedDocId)
    {
        var batch = await ReadLogAsync(node.Engine, node.CaptureCursor).ConfigureAwait(false);
        var local = batch.Entries.Where(e => string.Equals(e.OriginNode, node.Name, StringComparison.Ordinal)).ToArray();
        if (local.Length != 1
            || !string.Equals(local[0].Kind, expectedKind, StringComparison.Ordinal)
            || (expectedDocId is not null && !string.Equals(local[0].DocId, expectedDocId, StringComparison.Ordinal))
            || local[0].Hlc <= node.OriginHlc
            || batch.RestoreEpoch != node.RestoreEpoch)
        {
            throw new AssertFailureException("chaos-capture", $"Expected one local {expectedKind} op on {node.Name} after {node.CaptureCursor}");
        }

        var entry = local[0];
        foreach (var peer in _nodes)
        {
            if (peer != node)
            {
                _links[(node.Name, peer.Name)].Pending.Add(entry);
            }
        }

        node.CaptureCursor = batch.LastSeq;
        node.OriginHlc = entry.Hlc;
    }
}
