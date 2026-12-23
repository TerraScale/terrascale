using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;

namespace TerraScale.TearHost;

public sealed class LiveRefreshTrial : ITearTest
{
    private const int FirstWrites = 60;
    private const long LaterMilliseconds = 30L * 24 * 60 * 60 * 1000;

    private static readonly string[] NodeNames = ["nodeA", "nodeB", "nodeC"];

    private static readonly (string Op, int Weight)[] Ops =
    [
        ("write", 12), ("send", 8), ("schema", 2), ("bulk", 2), ("compact", 1), ("restore", 1), ("scene", 3), ("later", 1), ("crowd", 1),
    ];

    private readonly LiveNode[] _nodes;
    private readonly Dictionary<string, CreateCollectionRequest> _shapes;
    private readonly string _rootDirectory;
    private readonly int _seed;
    private int _step;
    private long _epoch;
    private bool _crowded;
    private bool _closed;

    private LiveRefreshTrial(LiveNode[] nodes, Dictionary<string, CreateCollectionRequest> shapes, string rootDirectory, int seed)
    {
        _nodes = nodes;
        _shapes = shapes;
        _rootDirectory = rootDirectory;
        _seed = seed;
    }

    public string Id => "live-refresh";

    public int MaxConcurrency => 1;

    public static async Task<LiveRefreshTrial> OpenAsync(TearRequest request)
    {
        var root = Path.Combine(request.DataDir, "live-refresh");
        await EngineHelpers.PrepareDirectoryAsync(root).ConfigureAwait(false);
        var seed = (int)(request.Seed % int.MaxValue);
        var shapes = LiveWorld.Collections.ToDictionary(static name => name, static name => new CreateCollectionRequest(name), StringComparer.Ordinal);
        var world = new LiveWorld(seed, shapes, new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal));
        foreach (var name in LiveWorld.Collections)
        {
            shapes[name] = world.Shape(name);
        }

        var queries = world.Queries();
        var nodes = NodeNames.Select(name =>
        {
            var clock = new TrialClock(request.NowNs);
            return new LiveNode(name, new DocumentEngine(Path.Combine(root, name), clock.Provider, name, 4), clock, new LiveWatch(queries));
        }).ToArray();
        var trial = new LiveRefreshTrial(nodes, shapes, root, seed);
        try
        {
            foreach (var name in LiveWorld.Collections)
            {
                await trial.CreateAsync(name).ConfigureAwait(false);
            }

            for (var i = 0; i < FirstWrites; i++)
            {
                var filled = new LiveWorld(EngineHelpers.StepSeed(seed, i), shapes, await StoredIdsAsync(nodes[0]).ConfigureAwait(false));
                await WriteAsync(nodes[0], filled).ConfigureAwait(false);
            }

            foreach (var node in nodes[1..])
            {
                await nodes[0].SendAsync(node, int.MaxValue).ConfigureAwait(false);
            }
        }
        catch
        {
            await trial.DisposeAsync().ConfigureAwait(false);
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

    public Task<JsonElement> ChoicesAsync()
    {
        var random = new Random(EngineHelpers.StepSeed(_seed, ++_step));
        var choices = new JsonArray();
        foreach (var (op, weight) in Ops)
        {
            var node = random.Next(_nodes.Length);
            choices.Add(new JsonObject
            {
                ["weight"] = weight,
                ["action"] = new JsonObject
                {
                    ["op"] = op,
                    ["node"] = NodeNames[node],
                    ["to"] = NodeNames[(node + 1 + random.Next(_nodes.Length - 1)) % _nodes.Length],
                    ["seed"] = random.Next(),
                },
            });
        }

        return Task.FromResult(EngineHelpers.ToElement(new JsonObject { ["choices"] = choices }));
    }

    public async Task<JsonElement> ActAsync(JsonElement action)
    {
        var op = action.GetProperty("op").GetString() ?? string.Empty;
        var seed = action.GetProperty("seed").GetInt32();
        var node = NodeByName(action.GetProperty("node").GetString());
        var world = new LiveWorld(seed, _shapes, await StoredIdsAsync(node).ConfigureAwait(false));
        node.Clock.Advance(world.Below(4));
        switch (op)
        {
            case "write":
                for (var count = 1 + world.Below(4); count > 0; count--)
                {
                    await WriteAsync(node, world).ConfigureAwait(false);
                }

                break;
            case "bulk":
                await WriteManyAsync(node, world).ConfigureAwait(false);
                break;
            case "send":
                var to = NodeByName(action.GetProperty("to").GetString());
                await node.SendAsync(to, world.Chance(0.5) ? 1 + world.Below(4) : 1000).ConfigureAwait(false);
                if (world.Chance(0.5))
                {
                    LiveNode.RequireServed(await to.Engine.DrainParkedOpsAsync(EngineHelpers.DatabaseKey).ConfigureAwait(false), "drain");
                }

                node = to;
                break;
            case "schema":
                node = _nodes[0];
                await ChangeSchemaAsync(world).ConfigureAwait(false);
                break;
            case "compact":
                await CompactAsync(node).ConfigureAwait(false);
                break;
            case "restore":
                await RestoreAsync(node).ConfigureAwait(false);
                break;
            case "later":
                foreach (var waiting in _nodes)
                {
                    waiting.Clock.Advance(LaterMilliseconds);
                }

                break;
            case "crowd":
                if (!_crowded)
                {
                    _crowded = true;
                    await LiveCrowd.PlayAsync(Path.Combine(_rootDirectory, "crowd")).ConfigureAwait(false);
                }

                break;
            case "scene":
                await new LiveScene(_nodes[0], _nodes[1], seed).PlayAsync().ConfigureAwait(false);
                break;
            default:
                throw new ProtocolErrorException("unknown action: " + op, null);
        }

        var before = node.Live.Kept;
        _ = await node.Live.RefreshAsync(node.Engine, _ => world.Chance(0.8)).ConfigureAwait(false);
        return EngineHelpers.ToElement(new JsonObject { ["op"] = op, ["kept"] = node.Live.Kept - before });
    }

    public async Task<JsonElement[]> ActRoundAsync(IReadOnlyList<JsonElement> actions) =>
        actions.Count == 1
            ? [await ActAsync(actions[0]).ConfigureAwait(false)]
            : throw new ProtocolErrorException("host doesn't support concurrent rounds", null);

    public Task<JsonElement> SettleAsync()
    {
        var kept = new JsonObject();
        foreach (var node in _nodes)
        {
            kept[node.Name] = node.Live.Kept;
        }

        return Task.FromResult(EngineHelpers.ToElement(new JsonObject { ["kept"] = kept }));
    }

    public async Task CheckAsync()
    {
        foreach (var node in _nodes)
        {
            _ = await node.Live.RefreshAsync(node.Engine).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        foreach (var node in _nodes)
        {
            await node.Engine.DisposeAsync().ConfigureAwait(false);
        }

        await EngineHelpers.DeleteDirectoryAsync(_rootDirectory).ConfigureAwait(false);
    }

    private async Task CreateAsync(string name) =>
        _ = EngineHelpers.RequireCreated(await _nodes[0].Engine.CreateCollectionAsync(EngineHelpers.DatabaseKey, _shapes[name]).ConfigureAwait(false));

    private static async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> StoredIdsAsync(LiveNode node)
    {
        var stored = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var name in LiveWorld.Collections)
        {
            var outcome = await node.Engine.QueryAsync(EngineHelpers.DatabaseKey, name, new QueryRequest(Limit: 50, IncludeTotal: false)).ConfigureAwait(false);
            stored[name] = outcome is QueryResponse response ? [.. response.Items.Select(static document => document.Id)] : [];
        }

        return stored;
    }

    private static async Task WriteAsync(LiveNode node, LiveWorld world)
    {
        var collection = world.Pick(LiveWorld.Collections);
        var roll = world.Below(100);
        var id = roll < 45 ? world.Pick(LiveWorld.Ids) : world.StoredId(collection);
        if (roll < 45)
        {
            LiveNode.RequireServed(await node.Engine.InsertDocumentAsync(EngineHelpers.DatabaseKey, collection, world.Body(collection, partial: false), id).ConfigureAwait(false), "insert");
        }
        else if (roll < 70)
        {
            var partial = world.Chance(0.7);
            LiveNode.RequireServed(await node.Engine.UpdateDocumentAsync(EngineHelpers.DatabaseKey, collection, id, world.Body(collection, partial), partial).ConfigureAwait(false), "update");
        }
        else if (roll < 90)
        {
            LiveNode.RequireServed(await node.Engine.DeleteDocumentAsync(EngineHelpers.DatabaseKey, collection, id).ConfigureAwait(false), "delete");
        }
        else
        {
            var target = world.Pick(LiveWorld.Collections);
            TransactionOperation[] operations =
            [
                new(TransactionOpKind.Upsert, collection, id, world.Body(collection, partial: false)),
                new(TransactionOpKind.Upsert, target, world.Pick(LiveWorld.Ids), world.Body(target, partial: false)),
            ];
            LiveNode.RequireServed(await node.Engine.ExecuteTransactionAsync(EngineHelpers.DatabaseKey, new TransactionRequest(operations)).ConfigureAwait(false), "transaction");
        }
    }

    private static async Task WriteManyAsync(LiveNode node, LiveWorld world)
    {
        var collection = world.Pick(LiveWorld.Collections);
        var where = world.Filter(collection, 1);
        LiveNode.RequireServed(
            world.Chance(0.6)
                ? await node.Engine.UpdateManyAsync(EngineHelpers.DatabaseKey, collection, new BulkUpdateRequest(where, world.Body(collection, partial: true))).ConfigureAwait(false)
                : await node.Engine.DeleteManyAsync(EngineHelpers.DatabaseKey, collection, new BulkDeleteRequest(where)).ConfigureAwait(false),
            "bulk write");
    }

    private async Task ChangeSchemaAsync(LiveWorld world)
    {
        var engine = _nodes[0].Engine;
        var collection = world.Pick(LiveWorld.Collections);
        var shape = _shapes[collection];
        var fields = shape.Fields ?? [];
        switch (world.Below(4))
        {
            case 0:
                var added = new FieldDefinition(world.Chance(0.5) ? "x" : "y", FieldType.Whole);
                if (await engine.AddFieldAsync(EngineHelpers.DatabaseKey, collection, added).ConfigureAwait(false) is CollectionDefinition)
                {
                    _shapes[collection] = shape with { Fields = [.. fields, added] };
                }

                break;
            case 1:
                var dropped = world.Pick<string>(["x", "y", "t", "up_id", "near"]);
                if (await engine.DropFieldAsync(EngineHelpers.DatabaseKey, collection, dropped).ConfigureAwait(false) is CollectionDefinition)
                {
                    _shapes[collection] = shape with { Fields = [.. fields.Where(field => field.Name != dropped)] };
                }

                break;
            case 2:
                LiveNode.RequireServed(await engine.CreateIndexAsync(EngineHelpers.DatabaseKey, collection, new CreateIndexRequest("late" + world.Below(50).ToString(CultureInfo.InvariantCulture), ["n"])).ConfigureAwait(false), "index");
                break;
            default:
                LiveNode.RequireServed(await engine.DropCollectionAsync(EngineHelpers.DatabaseKey, collection).ConfigureAwait(false), "drop collection");
                if (await engine.GetCollectionAsync(EngineHelpers.DatabaseKey, collection).ConfigureAwait(false) is CollectionNotFound)
                {
                    _shapes[collection] = world.Shape(collection);
                    await CreateAsync(collection).ConfigureAwait(false);
                }

                break;
        }
    }

    private async Task CompactAsync(LiveNode node)
    {
        if (await node.Engine.PullLocalOpLogBatchAsync(EngineHelpers.DatabaseKey, 0, 1, 1 << 20).ConfigureAwait(false) is not OpLogBatch log)
        {
            return;
        }

        var holds = _nodes.Where(peer => peer != node).Select(peer => new OpLogPeerHold(peer.Name, peer.Cursors.GetValueOrDefault(node.Name))).ToArray();
        var cutoff = node.Clock.Now.AddDays(1);
        LiveNode.RequireServed(await node.Engine.CompactOpLogAsync(
            EngineHelpers.DatabaseKey, new OpLogCompactionPlan(log.RestoreEpoch, holds, cutoff, cutoff, 0, 100, 10, TimeSpan.Zero)).ConfigureAwait(false), "compact");
    }

    private async Task RestoreAsync(LiveNode node)
    {
        if (node.Backup is not { } backup)
        {
            node.Backup = Path.Combine(_rootDirectory, node.Name + ".backup");
            LiveNode.RequireServed(await node.Engine.ExportSnapshotAsync(EngineHelpers.DatabaseKey, node.Backup, durable: false).ConfigureAwait(false), "backup");
            return;
        }

        node.Backup = null;
        LiveNode.RequireServed(await node.Engine.RestoreFromBackupAsync(EngineHelpers.DatabaseKey, backup, ++_epoch, RestoreAdmission.Operator).ConfigureAwait(false), "restore");
    }

    private LiveNode NodeByName(string? name) =>
        _nodes.FirstOrDefault(node => node.Name == name) ?? throw new DefectException($"unknown node '{name}'");
}
