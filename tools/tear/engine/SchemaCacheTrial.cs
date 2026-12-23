using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using TerraScale.Engine;
using TerraScale.Engine.Live;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;

namespace TerraScale.TearHost;

public sealed class SchemaCacheTrial : ITearTest
{
    private const string Parents = "parents";
    private const string Known = "k";
    private const int Readers = 3;
    private const int RacedChanges = 12;

    private static readonly (string Op, int Weight)[] Ops = [("race", 3), ("listener", 1), ("older-snapshot", 1), ("newer-schema", 1)];

    private readonly DocumentEngine _writer;
    private readonly DocumentEngine _follower;
    private readonly TrialClock _clock;
    private readonly string _rootDirectory;
    private readonly int _seed;
    private long _sentSeq;
    private int _step;
    private int _collections;
    private bool _closed;

    private SchemaCacheTrial(DocumentEngine writer, DocumentEngine follower, TrialClock clock, string rootDirectory, int seed)
    {
        _writer = writer;
        _follower = follower;
        _clock = clock;
        _rootDirectory = rootDirectory;
        _seed = seed;
    }

    public string Id => "schema-cache";

    public int MaxConcurrency => 1;

    public static async Task<SchemaCacheTrial> OpenAsync(TearRequest request)
    {
        var root = Path.Combine(request.DataDir, "schema-cache");
        await EngineHelpers.PrepareDirectoryAsync(root).ConfigureAwait(false);
        var clock = new TrialClock(request.NowNs);
        var trial = new SchemaCacheTrial(
            new DocumentEngine(Path.Combine(root, "writer"), clock.Provider, "schema-writer", 4),
            new DocumentEngine(Path.Combine(root, "follower"), clock.Provider, "schema-follower", 4),
            clock,
            root,
            (int)(request.Seed % int.MaxValue));
        try
        {
            await trial.CreateAsync(Parents).ConfigureAwait(false);
            await trial.SendAsync().ConfigureAwait(false);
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
        var collection = "c" + (++_collections).ToString(CultureInfo.InvariantCulture);
        _clock.Advance(1);
        await CreateAsync(collection).ConfigureAwait(false);
        await SendAsync().ConfigureAwait(false);
        switch (op)
        {
            case "race":
                await RaceAsync(collection).ConfigureAwait(false);
                break;
            case "listener":
                await ListenAsync(collection).ConfigureAwait(false);
                break;
            case "older-snapshot":
                await ChangeDuringLiveBatchAsync(collection, listed: false).ConfigureAwait(false);
                break;
            case "newer-schema":
                await ChangeDuringLiveBatchAsync(collection, listed: true).ConfigureAwait(false);
                break;
            default:
                throw new ProtocolErrorException("unknown op '" + op + "'", null);
        }

        return EngineHelpers.ToElement(new JsonObject { ["op"] = op, ["collection"] = collection });
    }

    public async Task<JsonElement[]> ActRoundAsync(IReadOnlyList<JsonElement> actions) =>
        actions.Count == 1
            ? [await ActAsync(actions[0]).ConfigureAwait(false)]
            : throw new ProtocolErrorException("host doesn't support concurrent rounds", null);

    public Task<JsonElement> SettleAsync() =>
        Task.FromResult(EngineHelpers.ToElement(new JsonObject { ["collections"] = _collections }));

    public Task CheckAsync() => Task.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        await _writer.DisposeAsync().ConfigureAwait(false);
        await _follower.DisposeAsync().ConfigureAwait(false);
        await EngineHelpers.DeleteDirectoryAsync(_rootDirectory).ConfigureAwait(false);
    }

    private async Task RaceAsync(string collection)
    {
        using var stop = new CancellationTokenSource();
        var answers = new KeptAnswer?[2 * Readers];
        var readers = Enumerable.Range(0, answers.Length).Select(reader => Task.Run(async () =>
        {
            var engine = reader < Readers ? _writer : _follower;
            while (!stop.IsCancellationRequested)
            {
                var epoch = engine.GetDatabaseWriteEpoch(EngineHelpers.DatabaseKey);
                var known = await FindAsync(engine, collection).ConfigureAwait(false);
                if (known is not null && engine.GetDatabaseWriteEpoch(EngineHelpers.DatabaseKey) == epoch)
                {
                    Volatile.Write(ref answers[reader], new KeptAnswer(epoch, known));
                }
            }
        })).ToArray();
        try
        {
            for (var i = 0; i < RacedChanges; i++)
            {
                var name = "n" + i.ToString(CultureInfo.InvariantCulture);
                await ChangeAsync(collection, name).ConfigureAwait(false);
                RequireKeptAnswers(_writer, answers.AsSpan(0, Readers), name);
                await RequireKnownAsync(_writer, collection, name).ConfigureAwait(false);
                await SendAsync().ConfigureAwait(false);
                RequireKeptAnswers(_follower, answers.AsSpan(Readers), name);
                await RequireKnownAsync(_follower, collection, name).ConfigureAwait(false);
            }
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(readers).ConfigureAwait(false);
        }
    }

    private async Task ListenAsync(string collection)
    {
        const string name = "told";
        _ = await FindAsync(_writer, collection).ConfigureAwait(false);
        var seen = new List<CollectionDefinition?>();
        using (_writer.AddLocalCommitListener(_ => seen.Add(FindAsync(_writer, collection).GetAwaiter().GetResult())))
        {
            RequireAltered(await _writer.AddFieldAsync(EngineHelpers.DatabaseKey, collection, new FieldDefinition(name, FieldType.Text)).ConfigureAwait(false));
        }

        if (seen.Count != 1 || !HasField(seen[0], name))
        {
            throw new AssertFailureException(
                "schema-known-to-listener", $"{collection}.{name} was added", "one call, with the new field in the list of collections", $"{seen.Count} calls, without it");
        }

        await SendAsync().ConfigureAwait(false);
        await RequireKnownAsync(_follower, collection, name, related: false).ConfigureAwait(false);
    }

    private async Task ChangeDuringLiveBatchAsync(string collection, bool listed)
    {
        const string name = "during";
        var specs = new Dictionary<string, LiveQuerySpec>(StringComparer.Ordinal)
        {
            ["known"] = new(collection, Query: new QueryRequest(Limit: 10)),
            ["new"] = new(collection, Query: new QueryRequest(new FilterNode(FilterOperator.Eq, name, EngineHelpers.ParseElement("\"v\"")), Limit: 10)),
        };
        var outcome = await _writer.ExecuteLiveBatchAsync(EngineHelpers.DatabaseKey, specs, onWatermark: async (_, _) =>
        {
            await ChangeAsync(collection, name).ConfigureAwait(false);
            if (listed)
            {
                _ = await FindAsync(_writer, collection).ConfigureAwait(false);
            }
        }).ConfigureAwait(false);
        await RequireKnownAsync(_writer, collection, name).ConfigureAwait(false);
        if (outcome is not LiveBatchResult batch
            || batch.Results.Values.Any(static result => result.Value is LiveQueryError { Code: LiveErrorCodes.StorageFailure }))
        {
            throw new AssertFailureException(
                "live-batch-reads-its-own-schema",
                $"{collection}.{name} was added while a live batch was reading",
                "answers from the schema that the batch reads",
                outcome is LiveBatchResult failed ? string.Join("; ", failed.Results.Select(static result => $"{result.Key}: {result.Value.Value}")) : $"{outcome.Value}");
        }

        await SendAsync().ConfigureAwait(false);
        await RequireKnownAsync(_follower, collection, name).ConfigureAwait(false);
    }

    private async Task CreateAsync(string collection) =>
        _ = EngineHelpers.RequireCreated(await _writer.CreateCollectionAsync(
            EngineHelpers.DatabaseKey, new CreateCollectionRequest(collection, CollectionMode.Schema, [new FieldDefinition(Known, FieldType.Text)])).ConfigureAwait(false));

    private async Task ChangeAsync(string collection, string name)
    {
        var changes = await Task.WhenAll(
            Task.Run(async () => await _writer.AddFieldAsync(EngineHelpers.DatabaseKey, collection, new FieldDefinition(name, FieldType.Text)).ConfigureAwait(false)),
            Task.Run(async () => await _writer.AddRelationAsync(EngineHelpers.DatabaseKey, collection, new RelationDefinition(RelationOf(name), Parents, Known, "id")).ConfigureAwait(false))).ConfigureAwait(false);
        foreach (var change in changes)
        {
            RequireAltered(change);
        }
    }

    private async Task SendAsync()
    {
        if (await _writer.PullOpLogBatchAsync(EngineHelpers.DatabaseKey, _sentSeq, 1000, 1 << 24).ConfigureAwait(false) is not OpLogBatch batch
            || await _follower.ApplyRemoteBatchAsync(EngineHelpers.DatabaseKey, batch.Entries, batch.RestoreEpoch, _writer.NodeId).ConfigureAwait(false) is not ApplyRemoteBatchResult applied)
        {
            throw new DefectException("the writer could not send its changes to the follower");
        }

        _sentSeq = Math.Max(_sentSeq, applied.LastProcessedSourceSeq);
    }

    private static async Task<CollectionDefinition?> FindAsync(DocumentEngine engine, string collection)
    {
        var listed = await engine.ListCollectionsAsync(EngineHelpers.DatabaseKey).ConfigureAwait(false);
        return listed switch
        {
            IReadOnlyList<CollectionDefinition> known => known.FirstOrDefault(found => string.Equals(found.Name, collection, StringComparison.Ordinal)),
            StorageFailure failure => throw new DefectException($"{engine.NodeId} cannot list its collections: {failure.Detail}"),
        };
    }

    private static async Task RequireKnownAsync(DocumentEngine engine, string collection, string name, bool related = true)
    {
        var known = await FindAsync(engine, collection).ConfigureAwait(false);
        if (!HasField(known, name) || (related && !known!.Relations.Any(relation => string.Equals(relation.Name, RelationOf(name), StringComparison.Ordinal))))
        {
            throw new AssertFailureException("schema-listed-after-change", $"{engine.NodeId} {collection}.{name}", "the new field and relation in the list of collections", "an older list");
        }

        _ = EngineHelpers.RequireStored(
            await engine.InsertDocumentAsync(EngineHelpers.DatabaseKey, collection, EngineHelpers.ParseElement($"{{\"{name}\":\"v\"}}")).ConfigureAwait(false),
            $"insert {collection} with the new field {name} on {engine.NodeId}");
    }

    private static void RequireKeptAnswers(DocumentEngine engine, ReadOnlySpan<KeptAnswer?> answers, string name)
    {
        var epoch = engine.GetDatabaseWriteEpoch(EngineHelpers.DatabaseKey);
        for (var i = 0; i < answers.Length; i++)
        {
            if (Volatile.Read(in answers[i]) is { } kept && kept.Epoch == epoch && !HasField(kept.Known, name))
            {
                throw new AssertFailureException("schema-in-kept-answers", $"{engine.NodeId} {kept.Known.Name}.{name}", "no answer without the new field for the current state of the database", "a reader may keep an older list");
            }
        }
    }

    private static void RequireAltered(AlterCollectionOutcome outcome)
    {
        if (outcome is not CollectionDefinition)
        {
            throw new AssertFailureException("schema-change", $"schema change was refused: {outcome.Value}");
        }
    }

    private static bool HasField(CollectionDefinition? known, string name) =>
        known is not null && known.Fields.Any(field => string.Equals(field.Name, name, StringComparison.Ordinal));

    private static string RelationOf(string name) => name + "_parent";

    private sealed record KeptAnswer(long Epoch, CollectionDefinition Known);
}
