using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using TerraScale.Engine;
using TerraScale.Engine.Live;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;

namespace TerraScale.TearHost;

public sealed class MovedChildTrial : ITearTest
{
    private const string Child = "c";
    private const string Line = "l";
    private const string Kept = "p3";
    private const string Removed = "p5";
    private const string Other = "p4";

    private const string Recreated = "Recreated";
    private const string Overruled = "Overruled";

    private const string PassingCascade = "PassingCascade";
    private const string PassingRestrict = "PassingRestrict";

    private const string Returning = "Returning";

    private static readonly string[] ReturningOrders = ["DMMMM", "MDMMM", "MMDMM", "MMMDM", "MMMMD"];
    private static readonly string[] PassingOrders = ["DMMM", "MDMM", "MMDM", "MMMD"];
    private static readonly string[] RecreatedOrders = ["DDM", "DMD", "MDD"];
    private static readonly string[] OverruledOrders = ["DDMM", "DMDM", "DMMD", "MDDM", "MDMD", "MMDD"];

    private readonly TrialClock _clock;
    private readonly string _rootDirectory;
    private readonly string[] _names = ["moved-deleter", "moved-mover"];
    private readonly DocumentEngine[] _engines;
    private readonly long[] _sent = new long[2];
    private int _round;
    private bool _closed;

    private MovedChildTrial(TrialClock clock, string rootDirectory)
    {
        _clock = clock;
        _rootDirectory = rootDirectory;
        _engines = [Open(0), Open(1)];
    }

    public string Id => "moved-child";

    public int MaxConcurrency => 1;

    public static async Task<MovedChildTrial> OpenAsync(TearRequest request)
    {
        var root = Path.Combine(request.DataDir, "moved-child");
        await EngineHelpers.PrepareDirectoryAsync(root).ConfigureAwait(false);
        return new MovedChildTrial(new TrialClock(request.NowNs), root);
    }

    public void SyncClock(ulong nowNs) => _clock.Sync(nowNs);

    public Task<JsonElement> ChoicesAsync()
    {
        var choices = new JsonArray();
        foreach (var onDelete in Enum.GetValues<OnDeleteAction>())
        {
            foreach (var last in (string[])["delete", "move", "edit"])
            {
                foreach (var first in (string[])["delete", "move"])
                {
                    foreach (var restart in new[] { false, true })
                    {
                        foreach (var leaves in onDelete is OnDeleteAction.Restrict && last is "move" ? [false] : new[] { false, true })
                        {
                            choices.Add(new JsonObject
                            {
                                ["weight"] = 1,
                                ["action"] = new JsonObject { ["op"] = onDelete.ToString(), ["last"] = last, ["first"] = first, ["restart"] = restart, ["leaves"] = leaves },
                            });
                        }
                    }
                }
            }
        }

        foreach (var (op, orders) in new[] { (Recreated, RecreatedOrders), (Overruled, OverruledOrders), (PassingCascade, PassingOrders), (PassingRestrict, PassingOrders), (Returning, ReturningOrders) })
        {
            foreach (var order in orders)
            {
                foreach (var restart in new[] { false, true })
                {
                    choices.Add(new JsonObject
                    {
                        ["weight"] = 1,
                        ["action"] = new JsonObject { ["op"] = op, ["order"] = order, ["restart"] = restart },
                    });
                }
            }
        }

        return Task.FromResult(EngineHelpers.ToElement(new JsonObject { ["choices"] = choices }));
    }

    public async Task<JsonElement> ActAsync(JsonElement action)
    {
        if (action.GetProperty("op").GetString() is Recreated or Overruled)
        {
            return await ActOnFirstParentAsync(action).ConfigureAwait(false);
        }

        if (action.GetProperty("op").GetString() is PassingCascade or PassingRestrict or Returning)
        {
            return await ActOnLineAsync(action).ConfigureAwait(false);
        }

        if (!Enum.TryParse<OnDeleteAction>(action.GetProperty("op").GetString(), out var onDelete))
        {
            throw new ProtocolErrorException("unknown op", null);
        }

        var last = action.GetProperty("last").GetString() ?? string.Empty;
        var deleteArrivesFirst = action.GetProperty("first").GetString() is "delete";
        var leaves = action.GetProperty("leaves").GetBoolean();
        var names = new Names((++_round).ToString(CultureInfo.InvariantCulture));
        await SetUpAsync(names, onDelete).ConfigureAwait(false);
        var watches = _engines.Select(_ => new LiveWatch(names.Queries)).ToArray();
        await RefreshAsync(watches).ConfigureAwait(false);

        if (last is "move")
        {
            await DeleteAsync(names).ConfigureAwait(false);
            await MoveAsync(names, leaves).ConfigureAwait(false);
        }
        else
        {
            await MoveAsync(names, leaves).ConfigureAwait(false);
            await DeleteAsync(names).ConfigureAwait(false);
        }

        if (last is "edit")
        {
            _clock.Advance(1);
            _ = EngineHelpers.RequireStored(
                await _engines[1].UpdateDocumentAsync(EngineHelpers.DatabaseKey, names.Parents, Removed, EngineHelpers.ParseElement("""{"n":2}"""), partial: true).ConfigureAwait(false),
                "edit the parent");
        }

        watches = await RestartAsync(action, names, watches).ConfigureAwait(false);
        await ExchangeAsync(names, watches, deleteArrivesFirst ? 0 : 1).ConfigureAwait(false);
        var restored = last is "edit" || (last is "move" && onDelete is OnDeleteAction.Restrict);
        var parents = restored ? $"{Kept},{Other},{Removed}" : $"{Kept},{Other}";
        var expected = leaves ? $"{parents} {Child}->{Other} {Line}"
            : restored ? $"{parents} {Child}->{Removed} {Line}"
            : onDelete is OnDeleteAction.SetNull ? $"{parents} {Child}->null {Line}"
            : $"{parents}  ";
        return await RequireStateAsync(action, names, expected).ConfigureAwait(false);
    }

    public async Task<JsonElement[]> ActRoundAsync(IReadOnlyList<JsonElement> actions) =>
        actions.Count == 1
            ? [await ActAsync(actions[0]).ConfigureAwait(false)]
            : throw new ProtocolErrorException("host doesn't support concurrent rounds", null);

    public Task<JsonElement> SettleAsync() =>
        Task.FromResult(EngineHelpers.ToElement(new JsonObject { ["rounds"] = _round }));

    public Task CheckAsync() => Task.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        foreach (var engine in _engines)
        {
            await engine.DisposeAsync().ConfigureAwait(false);
        }

        await EngineHelpers.DeleteDirectoryAsync(_rootDirectory).ConfigureAwait(false);
    }

    private async Task<JsonElement> ActOnFirstParentAsync(JsonElement action)
    {
        var overruled = action.GetProperty("op").GetString() is Overruled;
        var names = new Names((++_round).ToString(CultureInfo.InvariantCulture));
        await SetUpAsync(names, OnDeleteAction.Cascade).ConfigureAwait(false);
        var watches = _engines.Select(_ => new LiveWatch(names.Queries)).ToArray();
        await RefreshAsync(watches).ConfigureAwait(false);
        await PatchAsync(names.Children, Child, $$"""{"up":"{{(overruled ? Removed : Kept)}}"}""").ConfigureAwait(false);
        if (overruled)
        {
            await DeleteAsync(names).ConfigureAwait(false);
        }

        await DeleteAsync(names, Kept).ConfigureAwait(false);
        if (overruled)
        {
            await PatchAsync(names.Parents, Kept, """{"n":2}""").ConfigureAwait(false);
        }
        else
        {
            _clock.Advance(1);
            await InsertAsync(names.Parents, Kept, """{"n":9}""").ConfigureAwait(false);
        }

        watches = await RestartAsync(action, names, watches).ConfigureAwait(false);
        await DeliverAsync(action, names, watches).ConfigureAwait(false);
        await ExchangeAsync(names, watches, 0).ConfigureAwait(false);
        return await RequireStateAsync(action, names, overruled ? $"{Kept},{Other}  " : $"{Kept},{Other},{Removed}  ").ConfigureAwait(false);
    }

    private async Task<JsonElement> ActOnLineAsync(JsonElement action)
    {
        var names = new Names((++_round).ToString(CultureInfo.InvariantCulture));
        await SetUpAsync(names, action.GetProperty("op").GetString() is PassingRestrict ? OnDeleteAction.Restrict : OnDeleteAction.Cascade).ConfigureAwait(false);
        var watches = _engines.Select(_ => new LiveWatch(names.Queries)).ToArray();
        await RefreshAsync(watches).ConfigureAwait(false);
        await PatchAsync(names.Children, Child, $$"""{"up":"{{Removed}}"}""").ConfigureAwait(false);
        await PatchAsync(names.Lines, Line, $$"""{"up":"{{Child}}"}""").ConfigureAwait(false);
        await DeleteAsync(names).ConfigureAwait(false);
        var returning = action.GetProperty("op").GetString() is Returning;
        await PatchAsync(names.Children, Child, $$"""{"up":"{{(returning ? Removed : Other)}}"}""").ConfigureAwait(false);
        if (returning)
        {
            await PatchAsync(names.Parents, Removed, """{"n":2}""").ConfigureAwait(false);
        }

        watches = await RestartAsync(action, names, watches).ConfigureAwait(false);
        await DeliverAsync(action, names, watches).ConfigureAwait(false);
        await ExchangeAsync(names, watches, 0).ConfigureAwait(false);
        var state = await RequireStateAsync(action, names, returning ? $"{Kept},{Other},{Removed} {Child}->{Removed} {Line}" : $"{Kept},{Other} {Child}->{Other} {Line}").ConfigureAwait(false);
        var edited = (await ReadAsync(_engines[1], names.Lines).ConfigureAwait(false))[0].UpdatedAt;
        var observed = (await ReadAsync(_engines[0], names.Lines).ConfigureAwait(false))[0].UpdatedAt;
        return edited == observed
            ? state
            : throw new AssertFailureException("moved-child-keeps-line", $"{_engines[0].NodeId} after {action.GetRawText()}", $"{edited:O}", $"{observed:O}");
    }

    private async Task DeliverAsync(JsonElement action, Names names, LiveWatch[] watches)
    {
        foreach (var sender in action.GetProperty("order").GetString() ?? string.Empty)
        {
            await SendAsync(sender is 'D' ? 0 : 1, single: true).ConfigureAwait(false);
            await RefreshAsync(watches).ConfigureAwait(false);
            await RequireVersionsAsync(names).ConfigureAwait(false);
        }
    }

    private async Task<LiveWatch[]> RestartAsync(JsonElement action, Names names, LiveWatch[] watches)
    {
        if (!action.GetProperty("restart").GetBoolean())
        {
            return watches;
        }

        for (var i = 0; i < _engines.Length; i++)
        {
            await _engines[i].DisposeAsync().ConfigureAwait(false);
            _engines[i] = Open(i);
        }

        LiveWatch[] fresh = [.. _engines.Select(_ => new LiveWatch(names.Queries))];
        await RefreshAsync(fresh).ConfigureAwait(false);
        return fresh;
    }

    private async Task ExchangeAsync(Names names, LiveWatch[] watches, int first)
    {
        for (var pass = 0; pass < 3; pass++)
        {
            foreach (var from in new[] { first, 1 - first })
            {
                await SendAsync(from).ConfigureAwait(false);
                await RefreshAsync(watches).ConfigureAwait(false);
                await RequireVersionsAsync(names).ConfigureAwait(false);
            }
        }
    }

    private async Task<JsonElement> RequireStateAsync(JsonElement action, Names names, string expected)
    {
        foreach (var engine in _engines)
        {
            var observed = await DescribeAsync(engine, names).ConfigureAwait(false);
            if (!string.Equals(expected, observed, StringComparison.Ordinal))
            {
                throw new AssertFailureException("moved-child-converges", $"{engine.NodeId} after {action.GetRawText()}", expected, observed);
            }
        }

        return EngineHelpers.ToElement(new JsonObject { ["state"] = expected });
    }

    private async Task PatchAsync(string collection, string id, string json)
    {
        _clock.Advance(1);
        _ = EngineHelpers.RequireStored(
            await _engines[1].UpdateDocumentAsync(EngineHelpers.DatabaseKey, collection, id, EngineHelpers.ParseElement(json), partial: true).ConfigureAwait(false),
            $"patch {collection}/{id}");
    }

    private DocumentEngine Open(int node) => new(Path.Combine(_rootDirectory, _names[node]), _clock.Provider, _names[node], 4);

    private async Task SetUpAsync(Names names, OnDeleteAction onDelete)
    {
        var engine = _engines[0];
        _clock.Advance(1);
        _ = EngineHelpers.RequireCreated(await engine.CreateCollectionAsync(
            EngineHelpers.DatabaseKey, new CreateCollectionRequest(names.Parents, CollectionMode.Schemaless)).ConfigureAwait(false));
        _ = EngineHelpers.RequireCreated(await engine.CreateCollectionAsync(
            EngineHelpers.DatabaseKey, new CreateCollectionRequest(names.Children, CollectionMode.Schema, [new FieldDefinition("up", FieldType.Ref, RefCollection: names.Parents, OnDelete: onDelete)])).ConfigureAwait(false));
        _ = EngineHelpers.RequireCreated(await engine.CreateCollectionAsync(
            EngineHelpers.DatabaseKey, new CreateCollectionRequest(names.Lines, CollectionMode.Schema, [new FieldDefinition("up", FieldType.Ref, RefCollection: names.Children, OnDelete: OnDeleteAction.Cascade)])).ConfigureAwait(false));
        await InsertAsync(names.Parents, Kept, """{"n":1}""").ConfigureAwait(false);
        await InsertAsync(names.Parents, Other, """{"n":1}""").ConfigureAwait(false);
        await InsertAsync(names.Parents, Removed, """{"n":1}""").ConfigureAwait(false);
        await InsertAsync(names.Children, Child, $$"""{"up":"{{Kept}}"}""").ConfigureAwait(false);
        await InsertAsync(names.Lines, Line, $$"""{"up":"{{Child}}"}""").ConfigureAwait(false);
        await SendAsync(0).ConfigureAwait(false);
        await SendAsync(1).ConfigureAwait(false);
    }

    private async Task InsertAsync(string collection, string id, string json) =>
        _ = EngineHelpers.RequireStored(
            await _engines[0].InsertDocumentAsync(EngineHelpers.DatabaseKey, collection, EngineHelpers.ParseElement(json), id).ConfigureAwait(false),
            $"insert {collection}/{id}");

    private async Task MoveAsync(Names names, bool leaves)
    {
        foreach (var parent in leaves ? (string[])[Removed, Other] : [Removed])
        {
            _clock.Advance(1);
            _ = EngineHelpers.RequireStored(
                await _engines[1].UpdateDocumentAsync(EngineHelpers.DatabaseKey, names.Children, Child, EngineHelpers.ParseElement($$"""{"up":"{{parent}}"}"""), partial: true).ConfigureAwait(false),
                "move the child to " + parent);
        }
    }

    private async Task DeleteAsync(Names names, string parent = Removed)
    {
        _clock.Advance(1);
        _ = EngineHelpers.RequireDeleted(
            await _engines[0].DeleteDocumentAsync(EngineHelpers.DatabaseKey, names.Parents, parent).ConfigureAwait(false),
            "delete the parent " + parent);
    }

    private async Task SendAsync(int from, bool single = false)
    {
        var (source, target) = (_engines[from], _engines[1 - from]);
        if (await source.PullOpLogBatchAsync(EngineHelpers.DatabaseKey, _sent[from], 1000, 1 << 24).ConfigureAwait(false) is not OpLogBatch batch
            || await target.ApplyRemoteBatchAsync(EngineHelpers.DatabaseKey, single ? ThroughNextOwn(batch.Entries, source.NodeId) : batch.Entries, batch.RestoreEpoch, source.NodeId).ConfigureAwait(false) is not ApplyRemoteBatchResult applied)
        {
            throw new DefectException($"{source.NodeId} could not send its changes to {target.NodeId}");
        }

        if (applied.DeferredCount != 0 || applied.ParkedCount != 0)
        {
            throw new AssertFailureException("moved-child-applies", $"{target.NodeId} keeps changes of {source.NodeId} waiting: {applied}");
        }

        _sent[from] = Math.Max(_sent[from], applied.LastProcessedSourceSeq);
    }

    private static IReadOnlyList<OpLogEntry> ThroughNextOwn(IReadOnlyList<OpLogEntry> entries, string node)
    {
        var next = entries.TakeWhile(entry => !string.Equals(entry.OriginNode, node, StringComparison.Ordinal)).Count();
        return [.. entries.Take(next + 1)];
    }

    private async Task RefreshAsync(LiveWatch[] watches)
    {
        for (var i = 0; i < _engines.Length; i++)
        {
            _ = await watches[i].RefreshAsync(_engines[i]).ConfigureAwait(false);
        }
    }

    private async Task RequireVersionsAsync(Names names)
    {
        foreach (var engine in _engines)
        {
            var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = engine.ResolveDatabasePath(EngineHelpers.DatabaseKey),
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            }.ToString());
            await using (connection.ConfigureAwait(false))
            {
                await connection.OpenAsync().ConfigureAwait(false);
                foreach (var (collection, id) in names.Documents)
                {
                    var stored = await CountAsync(connection, $"SELECT COUNT(*) FROM \"col_{collection}\" WHERE id = $id;", collection, id).ConfigureAwait(false);
                    var live = await CountAsync(connection, "SELECT COUNT(*) FROM _ts_doc_versions WHERE collection = $collection AND doc_id = $id AND deleted = 0;", collection, id).ConfigureAwait(false);
                    if (stored != live)
                    {
                        throw new AssertFailureException(
                            "document-equals-version", $"{engine.NodeId} {collection}/{id}", $"{live} by its version", $"{stored} stored");
                    }
                }
            }
        }
    }

    private static async Task<long> CountAsync(SqliteConnection connection, string sql, string collection, string id)
    {
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false))
        {
            command.CommandText = sql;
            _ = command.Parameters.AddWithValue("$collection", collection);
            _ = command.Parameters.AddWithValue("$id", id);
            return await command.ExecuteScalarAsync().ConfigureAwait(false) is long count ? count : 0;
        }
    }

    private static async Task<string> DescribeAsync(DocumentEngine engine, Names names)
    {
        var parents = await ReadAsync(engine, names.Parents).ConfigureAwait(false);
        var children = await ReadAsync(engine, names.Children).ConfigureAwait(false);
        var lines = await ReadAsync(engine, names.Lines).ConfigureAwait(false);
        return string.Join(' ',
            string.Join(',', parents.Select(static doc => doc.Id)),
            string.Join(',', children.Select(static doc => doc.Id + "->" + (doc.Data.TryGetValue("up", out var up) && up.ValueKind == JsonValueKind.String ? up.GetString() : "null"))),
            string.Join(',', lines.Select(static doc => doc.Id)));
    }

    private static async Task<IReadOnlyList<StoredDocument>> ReadAsync(DocumentEngine engine, string collection)
    {
        var read = EngineHelpers.RequireQuery(
            await engine.QueryAsync(EngineHelpers.DatabaseKey, collection, new QueryRequest(Limit: 10)).ConfigureAwait(false), "read " + collection);
        return [.. read.OrderBy(static doc => doc.Id, StringComparer.Ordinal)];
    }

    private sealed class Names(string round)
    {
        public string Parents { get; } = "parents" + round;

        public string Children { get; } = "children" + round;

        public string Lines { get; } = "lines" + round;

        public IReadOnlyList<(string Collection, string Id)> Documents => [(Parents, Kept), (Parents, Other), (Parents, Removed), (Children, Child), (Lines, Line)];

        public IReadOnlyDictionary<string, LiveQuerySpec> Queries => new[] { Parents, Children, Lines }.ToDictionary(
            static collection => collection, static collection => new LiveQuerySpec(collection, Query: new QueryRequest(Limit: 10)), StringComparer.Ordinal);
    }
}
