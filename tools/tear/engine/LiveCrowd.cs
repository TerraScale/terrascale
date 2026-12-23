using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Live;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;

namespace TerraScale.TearHost;

internal static class LiveCrowd
{
    private const string People = "people";
    private const string Notes = "notes";
    private const int PeoplePerGroup = 10_000;
    private const int NoteCount = 1_000;
    private const int ChangedPerRound = 50;
    private const int Rounds = 3;
    private const int OperationsPerWrite = 100;

    private static readonly TimeSpan RefreshLimit = TimeSpan.FromSeconds(1);

    private static readonly Dictionary<string, LiveQuerySpec> Queries = new(StringComparer.Ordinal)
    {
        ["groups"] = Watch(new FilterNode(FilterOperator.In, Fields: ["n", "t"], Value: EngineHelpers.ParseElement("""[[0,"x"]]"""))),
        ["slow to check"] = Watch(new FilterNode(FilterOperator.Or, Children:
        [
            new FilterNode(FilterOperator.Eq, "n", EngineHelpers.ParseElement("0")),
            new FilterNode(FilterOperator.Relation, RelationName: "notes", RelationFilter: new FilterNode(
                FilterOperator.Relation, RelationName: "peers", RelationFilter: new FilterNode(FilterOperator.Eq, "g", EngineHelpers.ParseElement("2")))),
        ])),
        ["numbers"] = Watch(new FilterNode(FilterOperator.Gte, "m", EngineHelpers.ParseElement("5"))),
    };

    private static readonly string[] Unreached = ["groups", "numbers"];

    public static async Task PlayAsync(string directory)
    {
        await EngineHelpers.PrepareDirectoryAsync(directory).ConfigureAwait(false);
        await using var engine = new DocumentEngine(directory, TimeProvider.System, "crowd", 4);
        await FillAsync(engine).ConfigureAwait(false);
        var watch = new LiveWatch(Queries);
        var reading = new Dictionary<string, TimeSpan>(StringComparer.Ordinal);
        for (var round = 0; round < Rounds; round++)
        {
            watch.Forget();
            KeepFastest(reading, (await watch.RefreshAsync(engine).ConfigureAwait(false)).Evaluations);
        }

        var skipping = new Dictionary<string, TimeSpan>(StringComparer.Ordinal);
        var fastest = TimeSpan.MaxValue;
        for (var round = 0; round < Rounds; round++)
        {
            var first = round * ChangedPerRound;
            await WriteAsync(engine, TransactionOpKind.Update, People, Enumerable.Range(first, ChangedPerRound).Select(static i => (Name("b", i), """{"note":"changed"}"""))).ConfigureAwait(false);
            var refreshed = await watch.RefreshAsync(engine).ConfigureAwait(false);
            var taken = refreshed.Costs.Values.Aggregate(TimeSpan.Zero, static (sum, cost) => sum + cost);
            fastest = taken < fastest ? taken : fastest;
            KeepFastest(skipping, refreshed.Costs.Where(cost => !refreshed.Evaluations.ContainsKey(cost.Key)));
        }

        if (fastest > RefreshLimit)
        {
            throw new AssertFailureException(
                "live-refresh-in-time",
                $"{ChangedPerRound} changed documents among {2 * PeoplePerGroup} make a refresh of {Queries.Count} live queries slow",
                $"at most {Milliseconds(RefreshLimit)}",
                $"{Milliseconds(fastest)} in the fastest of {Rounds} rounds");
        }

        foreach (var key in Unreached)
        {
            if (!skipping.TryGetValue(key, out var taken) || taken > reading[key] / 2)
            {
                throw new AssertFailureException(
                    "live-refresh-skips",
                    $"no changed document can reach the live query '{key}', but leaving it out saves nothing",
                    $"less than half of the {Milliseconds(reading[key])} that reading it takes",
                    skipping.ContainsKey(key) ? Milliseconds(taken) : "it is read again each time");
            }
        }
    }

    private static void KeepFastest(Dictionary<string, TimeSpan> fastest, IEnumerable<KeyValuePair<string, TimeSpan>> times)
    {
        foreach (var (key, time) in times)
        {
            fastest[key] = fastest.TryGetValue(key, out var known) && known < time ? known : time;
        }
    }

    private static string Milliseconds(TimeSpan time) => time.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture) + " ms";

    private static async Task FillAsync(DocumentEngine engine)
    {
        await CreateAsync(engine, new CreateCollectionRequest(Notes, Relations: [new RelationDefinition("peers", Notes, "g", "g", Many: true)])).ConfigureAwait(false);
        await CreateAsync(engine, new CreateCollectionRequest(
            People,
            Indexes: [new IndexDefinition("by_group", ["n", "t"])],
            Relations: [new RelationDefinition("notes", Notes, "n", "g", Many: true)])).ConfigureAwait(false);
        await WriteAsync(engine, TransactionOpKind.Upsert, Notes, Enumerable.Range(0, NoteCount).Select(static i => (Name("k", i), """{"g":1}"""))).ConfigureAwait(false);
        await WriteAsync(engine, TransactionOpKind.Upsert, People, Enumerable.Range(0, PeoplePerGroup).Select(static i => (Name("a", i), """{"n":0,"t":"x","m":1}"""))).ConfigureAwait(false);
        await WriteAsync(engine, TransactionOpKind.Upsert, People, Enumerable.Range(0, PeoplePerGroup).Select(static i => (Name("b", i), """{"n":1,"t":"x","m":1}"""))).ConfigureAwait(false);
    }

    private static async Task CreateAsync(DocumentEngine engine, CreateCollectionRequest request) =>
        _ = EngineHelpers.RequireCreated(await engine.CreateCollectionAsync(EngineHelpers.DatabaseKey, request).ConfigureAwait(false));

    private static async Task WriteAsync(DocumentEngine engine, TransactionOpKind kind, string collection, IEnumerable<(string Id, string Body)> documents)
    {
        foreach (var part in documents.Chunk(OperationsPerWrite))
        {
            var operations = part.Select(document => new TransactionOperation(kind, collection, document.Id, EngineHelpers.ParseElement(document.Body))).ToArray();
            var written = await engine.ExecuteTransactionAsync(EngineHelpers.DatabaseKey, new TransactionRequest(operations)).ConfigureAwait(false);
            if (written is not TransactionResponse)
            {
                throw new DefectException($"the crowd cannot write to {collection}: {written.Value}");
            }
        }
    }

    private static LiveQuerySpec Watch(FilterNode where) => new(People, Query: new QueryRequest(where, Limit: 20, IncludeTotal: false));

    private static string Name(string group, int number) => group + number.ToString("D5", CultureInfo.InvariantCulture);
}
