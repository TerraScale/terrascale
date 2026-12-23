using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;

namespace TerraScale.TearHost;

public sealed class VectorCacheTrial : ITearTest
{
    private const string Mixed = "mixed";
    private const string Wide = "wide";
    private const string ShortLived = "short-lived";
    private const int RacedDocuments = 40;
    private const int Searchers = 4;
    private const int WideFields = 300;
    private const int MostFieldsPerDatabase = 256;
    private const int MostEmptyFieldsPerDatabase = 64;
    private const int UnknownFields = 200;
    private const string LateField = "late";
    private const int SearchLimit = 100;
    private const long LaterMilliseconds = 30L * 24 * 60 * 60 * 1000;
    private const double Tolerance = 1e-9;

    private static readonly double[] Probe = [1, 0.5, -0.25];
    private static readonly string[] Ids = [.. Enumerable.Range(0, 12).Select(static i => "m" + i.ToString(CultureInfo.InvariantCulture))];

    private static readonly (string Op, int Weight)[] Ops =
        [("write", 10), ("field", 3), ("race", 2), ("wide", 1), ("delete-database", 1), ("two-nodes", 1), ("later", 1)];

    private readonly DocumentEngine _engine;
    private readonly TrialClock _clock;
    private readonly string _rootDirectory;
    private readonly int _seed;
    private bool _declared;
    private int _step;
    private bool _closed;

    private VectorCacheTrial(DocumentEngine engine, TrialClock clock, string rootDirectory, int seed)
    {
        _engine = engine;
        _clock = clock;
        _rootDirectory = rootDirectory;
        _seed = seed;
    }

    public string Id => "vector-cache";

    public int MaxConcurrency => 1;

    public static async Task<VectorCacheTrial> OpenAsync(TearRequest request)
    {
        var root = Path.Combine(request.DataDir, "vector-cache");
        await EngineHelpers.PrepareDirectoryAsync(root).ConfigureAwait(false);
        var clock = new TrialClock(request.NowNs);
        var trial = new VectorCacheTrial(new DocumentEngine(root, clock.Provider, "vector-node", 4), clock, root, (int)(request.Seed % int.MaxValue));
        try
        {
            await trial.CreateAsync(EngineHelpers.DatabaseKey, Mixed).ConfigureAwait(false);
            await trial.CreateAsync(EngineHelpers.DatabaseKey, Wide).ConfigureAwait(false);
            var fields = Enumerable.Range(0, WideFields).Select(static i => $"\"{WideField(i)}\":[1,{i.ToString(CultureInfo.InvariantCulture)}]");
            await trial.StoreAsync(EngineHelpers.DatabaseKey, Wide, "w", "{" + string.Join(",", fields) + "}").ConfigureAwait(false);
        }
        catch
        {
            await trial.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        return trial;
    }

    public void SyncClock(ulong nowNs) => _clock.Sync(nowNs);

    public Task<JsonElement> ChoicesAsync()
    {
        var random = new Random(EngineHelpers.StepSeed(_seed, ++_step));
        var choices = new JsonArray();
        foreach (var (op, weight) in Ops)
        {
            choices.Add(new JsonObject
            {
                ["weight"] = weight,
                ["action"] = new JsonObject { ["op"] = op, ["seed"] = random.Next() },
            });
        }

        return Task.FromResult(EngineHelpers.ToElement(new JsonObject { ["choices"] = choices }));
    }

    public async Task<JsonElement> ActAsync(JsonElement action)
    {
        var op = action.GetProperty("op").GetString() ?? string.Empty;
        var seed = action.GetProperty("seed").GetInt32();
        if (seed % 4 == 0)
        {
            _clock.Advance(1);
        }

        switch (op)
        {
            case "write":
                await WriteAsync(new Random(seed)).ConfigureAwait(false);
                break;
            case "field":
                await ToggleFieldAsync().ConfigureAwait(false);
                break;
            case "race":
                await RaceSchemaChangeAsync("race" + seed.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
                break;
            case "two-nodes":
                await WriteOnTwoNodesAtOnceAsync().ConfigureAwait(false);
                break;
            case "wide":
                await SearchManyFieldsAsync().ConfigureAwait(false);
                break;
            case "later":
                _clock.Advance(LaterMilliseconds);
                break;
            case "delete-database":
                await DeleteDatabaseAsync().ConfigureAwait(false);
                break;
            default:
                throw new ProtocolErrorException("unknown action: " + op, null);
        }

        await CheckAsync().ConfigureAwait(false);
        return EngineHelpers.ToElement(new JsonObject { ["op"] = op, ["fields"] = _engine.VectorCacheUsage.Fields });
    }

    public async Task<JsonElement[]> ActRoundAsync(IReadOnlyList<JsonElement> actions) =>
        actions.Count == 1
            ? [await ActAsync(actions[0]).ConfigureAwait(false)]
            : throw new ProtocolErrorException("host doesn't support concurrent rounds", null);

    public Task<JsonElement> SettleAsync() =>
        Task.FromResult(EngineHelpers.ToElement(new JsonObject { ["fields"] = _engine.VectorCacheUsage.Fields }));

    public async Task CheckAsync()
    {
        foreach (var field in new[] { "v", "deep.v" })
        {
            for (var repeat = 0; repeat < 2; repeat++)
            {
                await CompareAsync(Mixed, field, null).ConfigureAwait(false);
                await CompareAsync(Mixed, field, 1).ConfigureAwait(false);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        await _engine.DisposeAsync().ConfigureAwait(false);
        await EngineHelpers.DeleteDirectoryAsync(_rootDirectory).ConfigureAwait(false);
    }

    private async Task CreateAsync(string database, string collection) =>
        _ = EngineHelpers.RequireCreated(await _engine.CreateCollectionAsync(
            database, new CreateCollectionRequest(collection, CollectionMode.Hybrid, [new FieldDefinition("k", FieldType.Whole)])).ConfigureAwait(false));

    private async Task StoreAsync(string database, string collection, string id, string body) =>
        _ = EngineHelpers.RequireStored(
            await _engine.InsertDocumentAsync(database, collection, EngineHelpers.ParseElement(body), id).ConfigureAwait(false), $"insert {collection}/{id}");

    private async Task WriteAsync(Random random)
    {
        for (var count = random.Next(1, 6); count > 0; count--)
        {
            var id = Ids[random.Next(Ids.Length)];
            var changes = EngineHelpers.ParseElement(random.Next(4) switch
            {
                0 => $"{{\"k\":{Digit(random)}}}",
                1 => $"{{\"deep\":{{\"v\":{Vector(random)}}}}}",
                2 => "{\"v\":null}",
                _ => $"{{\"v\":{Vector(random)},\"k\":{Digit(random)}}}",
            });
            var exists = await _engine.GetDocumentAsync(EngineHelpers.DatabaseKey, Mixed, id).ConfigureAwait(false) is StoredDocument;
            if (!exists)
            {
                _ = EngineHelpers.RequireStored(await _engine.InsertDocumentAsync(EngineHelpers.DatabaseKey, Mixed, changes, id).ConfigureAwait(false), "insert " + id);
            }
            else if (random.Next(5) == 0)
            {
                _ = EngineHelpers.RequireDeleted(await _engine.DeleteDocumentAsync(EngineHelpers.DatabaseKey, Mixed, id).ConfigureAwait(false), "delete " + id);
            }
            else
            {
                _ = EngineHelpers.RequireStored(await _engine.UpdateDocumentAsync(EngineHelpers.DatabaseKey, Mixed, id, changes, partial: true).ConfigureAwait(false), "update " + id);
            }

            await CheckAsync().ConfigureAwait(false);
        }
    }

    private async Task WriteOnTwoNodesAtOnceAsync()
    {
        var root = Path.Combine(_rootDirectory, "pair");
        await EngineHelpers.PrepareDirectoryAsync(root).ConfigureAwait(false);
        var clock = new ManualTimeProvider(_clock.Now);
        await using (var first = new DocumentEngine(Path.Combine(root, "a"), clock, "pair-a", 2))
        await using (var second = new DocumentEngine(Path.Combine(root, "b"), clock, "pair-b", 2))
        {
            _ = EngineHelpers.RequireCreated(await first.CreateCollectionAsync(EngineHelpers.DatabaseKey, new CreateCollectionRequest(Mixed)).ConfigureAwait(false));
            _ = EngineHelpers.RequireStored(await first.InsertDocumentAsync(EngineHelpers.DatabaseKey, Mixed, EngineHelpers.ParseElement("{\"v\":[1,0,0]}"), "p").ConfigureAwait(false), "insert p");
            await SendAsync(first, second).ConfigureAwait(false);
            clock.Advance(TimeSpan.FromSeconds(1));
            _ = EngineHelpers.RequireStored(await first.UpdateDocumentAsync(EngineHelpers.DatabaseKey, Mixed, "p", EngineHelpers.ParseElement("{\"v\":[1,2,3]}"), partial: true).ConfigureAwait(false), "update p");
            _ = EngineHelpers.RequireStored(await second.UpdateDocumentAsync(EngineHelpers.DatabaseKey, Mixed, "p", EngineHelpers.ParseElement("{\"v\":[3,-1,2]}"), partial: true).ConfigureAwait(false), "update p");
            await CompareAsync(first, Mixed, "v", null).ConfigureAwait(false);
            await CompareAsync(second, Mixed, "v", null).ConfigureAwait(false);
            await SendAsync(second, first).ConfigureAwait(false);
            await SendAsync(first, second).ConfigureAwait(false);
            await CompareAsync(first, Mixed, "v", null).ConfigureAwait(false);
            await CompareAsync(second, Mixed, "v", null).ConfigureAwait(false);
        }

        await EngineHelpers.DeleteDirectoryAsync(root).ConfigureAwait(false);
    }

    private static async Task SendAsync(DocumentEngine from, DocumentEngine to)
    {
        if (await from.PullOpLogBatchAsync(EngineHelpers.DatabaseKey, 0, 1000, 1 << 20).ConfigureAwait(false) is not OpLogBatch batch
            || await to.ApplyRemoteBatchAsync(EngineHelpers.DatabaseKey, batch.Entries, batch.RestoreEpoch, from.NodeId).ConfigureAwait(false) is not ApplyRemoteBatchResult)
        {
            throw new DefectException($"{from.NodeId} could not send its changes to {to.NodeId}");
        }
    }

    private async Task ToggleFieldAsync()
    {
        RequireAltered(_declared
            ? await _engine.DropFieldAsync(EngineHelpers.DatabaseKey, Mixed, "v").ConfigureAwait(false)
            : await _engine.AddFieldAsync(EngineHelpers.DatabaseKey, Mixed, new FieldDefinition("v", FieldType.Json)).ConfigureAwait(false));
        _declared = !_declared;
    }

    private async Task RaceSchemaChangeAsync(string collection)
    {
        await CreateAsync(EngineHelpers.DatabaseKey, collection).ConfigureAwait(false);
        for (var i = 0; i < RacedDocuments; i++)
        {
            await StoreAsync(EngineHelpers.DatabaseKey, collection, "r" + i.ToString(CultureInfo.InvariantCulture), $"{{\"v\":[1,{i.ToString(CultureInfo.InvariantCulture)},0],\"k\":1}}").ConfigureAwait(false);
        }

        using var stop = new CancellationTokenSource();
        var searches = Enumerable.Range(0, Searchers).Select(searcher => Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                _ = await SearchAsync(EngineHelpers.DatabaseKey, collection, "v", null).ConfigureAwait(false);
            }
        })).ToArray();
        try
        {
            await Task.Delay(2).ConfigureAwait(false);
            RequireAltered(await _engine.AddFieldAsync(EngineHelpers.DatabaseKey, collection, new FieldDefinition("v", FieldType.Json)).ConfigureAwait(false));
            await Task.Delay(2).ConfigureAwait(false);
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(searches).ConfigureAwait(false);
        }

        await RequireCountAsync(collection, RacedDocuments).ConfigureAwait(false);
        await StoreAsync(EngineHelpers.DatabaseKey, collection, "later", "{\"k\":9}").ConfigureAwait(false);
        await RequireCountAsync(collection, RacedDocuments).ConfigureAwait(false);
    }

    private async Task RequireCountAsync(string collection, int expected)
    {
        await CompareAsync(collection, "v", null).ConfigureAwait(false);
        var found = await SearchAsync(EngineHelpers.DatabaseKey, collection, "v", null).ConfigureAwait(false);
        if (found.Count != expected)
        {
            throw new AssertFailureException("vector-schema-race", $"{collection}: {found.Count} of {expected} documents found after the field was added");
        }
    }

    private async Task SearchManyFieldsAsync()
    {
        for (var i = 0; i < WideFields; i++)
        {
            var found = await SearchAsync(EngineHelpers.DatabaseKey, Wide, WideField(i), null, [1, i]).ConfigureAwait(false);
            if (found.Count != 1 || Math.Abs(found[0].Score - 1) > Tolerance)
            {
                throw new AssertFailureException("vector-many-fields", $"field {i} finds {found.Count} documents");
            }
        }

        var kept = _engine.VectorCacheUsage;
        if (kept.Fields > MostFieldsPerDatabase)
        {
            throw new AssertFailureException("vector-field-limit", $"{kept.Fields} fields are kept for one database");
        }

        for (var i = 0; i < UnknownFields; i++)
        {
            var found = await SearchAsync(EngineHelpers.DatabaseKey, Wide, "none" + i.ToString(CultureInfo.InvariantCulture), null).ConfigureAwait(false);
            if (found.Count != 0)
            {
                throw new AssertFailureException("vector-unknown-field", $"a field without vectors finds {found.Count} documents");
            }
        }

        var after = _engine.VectorCacheUsage;
        if (after.Fields != kept.Fields || after.EmptyFields is 0 or > MostEmptyFieldsPerDatabase)
        {
            throw new AssertFailureException("vector-unknown-field", $"fields without vectors changed what is kept from {kept} to {after}");
        }

        await RequireLateAsync(0).ConfigureAwait(false);
        await StoreAsync(EngineHelpers.DatabaseKey, Wide, LateField, $"{{\"{LateField}\":[1,2,3]}}").ConfigureAwait(false);
        await RequireLateAsync(1).ConfigureAwait(false);
        _ = EngineHelpers.RequireDeleted(await _engine.DeleteDocumentAsync(EngineHelpers.DatabaseKey, Wide, LateField).ConfigureAwait(false), "delete " + LateField);
        await RequireLateAsync(0).ConfigureAwait(false);
    }

    private async Task RequireLateAsync(int expected)
    {
        for (var repeat = 0; repeat < 2; repeat++)
        {
            var found = await SearchAsync(EngineHelpers.DatabaseKey, Wide, LateField, null).ConfigureAwait(false);
            if (found.Count != expected)
            {
                throw new AssertFailureException("vector-late-field", $"search {repeat} finds {found.Count} of {expected} documents");
            }
        }
    }

    private async Task DeleteDatabaseAsync()
    {
        var before = _engine.VectorCacheUsage;
        await CreateAsync(ShortLived, Mixed).ConfigureAwait(false);
        await StoreAsync(ShortLived, Mixed, "s", "{\"v\":[1,2,3]}").ConfigureAwait(false);
        for (var repeat = 0; repeat < 2; repeat++)
        {
            if ((await SearchAsync(ShortLived, Mixed, "v", null).ConfigureAwait(false)).Count != 1
                || (await SearchAsync(ShortLived, Mixed, "none", null).ConfigureAwait(false)).Count != 0)
            {
                throw new AssertFailureException("vector-delete-database", "the new database does not find exactly its document");
            }
        }

        var outcome = await _engine.DeleteDatabaseAsync(ShortLived).ConfigureAwait(false);
        _ = outcome switch
        {
            DatabaseDeleted deleted => deleted,
            DatabaseBusy => throw new DefectException("delete database: busy"),
            StorageFailure failure => throw new DefectException("delete database: " + failure.Detail),
        };
        _clock.Advance(120_000);
        var after = _engine.VectorCacheUsage;
        if (after.Fields > before.Fields || after.EmptyFields > before.EmptyFields || (after is { Fields: 0, EmptyFields: 0 } && after.Bytes != 0))
        {
            throw new AssertFailureException("vector-delete-database", $"{before} was kept before, {after} after the database was deleted");
        }
    }

    private Task CompareAsync(string collection, string field, int? number) => CompareAsync(_engine, collection, field, number);

    private async Task CompareAsync(DocumentEngine engine, string collection, string field, int? number)
    {
        var where = number is { } k ? new FilterNode(FilterOperator.Eq, "k", EngineHelpers.ParseElement(k.ToString(CultureInfo.InvariantCulture))) : null;
        var found = await SearchAsync(engine, EngineHelpers.DatabaseKey, collection, field, where).ConfigureAwait(false);
        var documents = EngineHelpers.RequireQuery(
            await engine.QueryAsync(EngineHelpers.DatabaseKey, collection, new QueryRequest(where, Limit: SearchLimit)).ConfigureAwait(false), "read documents");
        var expected = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var document in documents)
        {
            if (ScoreOf(document, field) is { } score)
            {
                expected[document.Id] = score;
            }
        }

        var ordered = !found.Zip(found.Skip(1)).Any(static pair => pair.First.Score < pair.Second.Score);
        if (!ordered || found.Count != expected.Count
            || found.Any(hit => !expected.TryGetValue(hit.Id, out var score) || Math.Abs(score - hit.Score) > Tolerance))
        {
            throw new AssertFailureException(
                "vector-search-equals-documents",
                $"{collection}.{field} k={number?.ToString(CultureInfo.InvariantCulture) ?? "any"} declared={_declared}",
                string.Join(";", expected.OrderBy(static pair => pair.Key, StringComparer.Ordinal).Select(static pair => $"{pair.Key}={pair.Value:R}")),
                string.Join(";", found.OrderBy(static hit => hit.Id, StringComparer.Ordinal).Select(static hit => $"{hit.Id}={hit.Score:R}")));
        }
    }

    private static double? ScoreOf(StoredDocument document, string field)
    {
        var path = field.Split('.');
        if (!document.Data.TryGetValue(path[0], out var value))
        {
            return null;
        }

        foreach (var name in path.Skip(1))
        {
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(name, out value))
            {
                return null;
            }
        }

        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != Probe.Length)
        {
            return null;
        }

        var vector = value.EnumerateArray().Select(static item => item.GetDouble()).ToArray();
        var length = Math.Sqrt(vector.Sum(static item => item * item) * Probe.Sum(static item => item * item));
        return length == 0 ? null : vector.Zip(Probe).Sum(static pair => pair.First * pair.Second) / length;
    }

    private Task<IReadOnlyList<VectorSearchHit>> SearchAsync(string database, string collection, string field, FilterNode? where, IReadOnlyList<double>? probe = null) =>
        SearchAsync(_engine, database, collection, field, where, probe);

    private static async Task<IReadOnlyList<VectorSearchHit>> SearchAsync(DocumentEngine engine, string database, string collection, string field, FilterNode? where, IReadOnlyList<double>? probe = null)
    {
        var outcome = await engine.VectorSearchAsync(database, collection, new VectorSearchRequest(field, probe ?? Probe, where, SearchLimit)).ConfigureAwait(false);
        return outcome switch
        {
            VectorSearchResult result => result.Response.Items,
            CollectionNotFound or EngineValidationFailure or VectorSearchBudgetExceeded => throw new AssertFailureException("vector-search", $"search was refused: {outcome.Value}"),
            StorageFailure failure => throw new DefectException("vector search: " + failure.Detail),
        };
    }

    private static void RequireAltered(AlterCollectionOutcome outcome)
    {
        if (outcome is not CollectionDefinition)
        {
            throw new AssertFailureException("vector-schema", $"schema change was refused: {outcome.Value}");
        }
    }

    private static string WideField(int index) => "f" + index.ToString(CultureInfo.InvariantCulture);

    private static string Digit(Random random) => random.Next(3).ToString(CultureInfo.InvariantCulture);

    private static string Vector(Random random) =>
        $"[{(random.Next(9) - 4).ToString(CultureInfo.InvariantCulture)},{(random.Next(9) - 4).ToString(CultureInfo.InvariantCulture)},{random.Next(1, 5).ToString(CultureInfo.InvariantCulture)}]";
}
