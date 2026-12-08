using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using TerraScale.Sdk;

namespace TerraScaleFeatureBench;

public sealed partial class RealtimeBench(BenchEnv env, BenchRunner runner, TerraScaleClient client)
{
    private DatabaseClient _db = null!;
    private CollectionClient<Article> _articles = null!;
    private string _authorId = string.Empty;

    private TimeSpan Timeout => TimeSpan.FromMilliseconds(env.W("realtime", "timeoutMs"));

    public async Task RunAsync()
    {
        _db = client.Database(env.ProjectId, env.MainDb);
        var authors = _db.Collection<Author>();
        _articles = _db.Collection<Article>();
        var ready = await runner.SetupAsync("realtime", "realtime_setup", async () =>
        {
            Ok.CollectionOrExists(await authors.CreateCollectionAsync(Fixtures.AuthorsSchema()), "create authors");
            Ok.CollectionOrExists(await _articles.CreateCollectionAsync(Fixtures.ArticlesSchema()), "create articles");
            _authorId = Ok.Doc(
                await authors.InsertAsync(new Author("Realtime Author", $"rt-{env.Slug}-{env.RunTag}@example.com", "gru")),
                "seed realtime author").Id;
        });
        if (!ready)
        {
            return;
        }
        await runner.RunSafeAsync("realtime", "live_query_e2e", LiveQueryE2EAsync);
        await runner.RunSafeAsync("realtime", "live_optimistic_mutate", LiveOptimisticAsync);
        await runner.RunSafeAsync("realtime", "live_fanout", LiveFanoutAsync);
        await runner.RunSafeAsync("realtime", "live_agg_search", LiveAggSearchAsync);
        await runner.RunSafeAsync("realtime", "sse_change_stream", SseChangeStreamAsync);
        await runner.RunSafeAsync("realtime", "sse_resume", SseResumeAsync);
    }

    private static Task WaitLiveAsync(Func<LiveStatus> status, TimeSpan timeout, string label) =>
        Wait.UntilAsync(() => status() == LiveStatus.Live, timeout, () => $"{label} did not become live ({status()})");

    private Article Make(int i, string category, string title) =>
        Fixtures.MakeArticle(i, _authorId, env.Categories, category) with { Title = title, Views = 0 };

    private async Task<FeatureBenchRow> LiveQueryE2EAsync()
    {
        var liveInserts = env.W("realtime", "liveInserts");
        var liveUpdates = env.W("realtime", "liveUpdates");
        var timeout = Timeout;
        var category = $"live_{env.Slug}_{env.RunTag}";
        var insertIssued = new ConcurrentDictionary<int, long>();
        var insertSeen = new ConcurrentDictionary<int, long>();
        var updateIssued = new ConcurrentDictionary<int, long>();
        var updateSeen = new ConcurrentDictionary<int, long>();

        await using var live = _db.Live();
        using var feed = live.Query<Article>("articles", q => q.WhereEq("category", category).Limit(500));
        void Observe()
        {
            var t = Stopwatch.GetTimestamp();
            foreach (var row in feed.Current.Items)
            {
                if (row.Data.Title.StartsWith("rt-live-", StringComparison.Ordinal)
                    && int.TryParse(row.Data.Title.AsSpan(8), out var idx)
                    && insertIssued.ContainsKey(idx))
                {
                    insertSeen.TryAdd(idx, t);
                }
                var marker = (int)row.Data.Views - 60_000;
                if (marker >= 0 && updateIssued.ContainsKey(marker))
                {
                    updateSeen.TryAdd(marker, t);
                }
            }
        }
        feed.Changed += Observe;
        await WaitLiveAsync(() => feed.Current.Status, timeout, "live query");
        var ids = new List<string>(liveInserts);
        var started = Stopwatch.GetTimestamp();
        for (var i = 0; i < liveInserts; i++)
        {
            insertIssued[i] = Stopwatch.GetTimestamp();
            ids.Add(Ok.Doc(await _articles.InsertAsync(Make(i, category, $"rt-live-{i}")), $"live insert {i}").Id);
        }
        for (var i = 0; i < liveUpdates; i++)
        {
            updateIssued[i] = Stopwatch.GetTimestamp();
            Ok.Doc(await _articles.UpdateAsync(ids[i % ids.Count], new JsonObject { ["views"] = 60_000 + i }), $"live update {i}");
        }
        await Wait.UntilAsync(
            () => insertSeen.Count >= liveInserts && updateSeen.Count >= liveUpdates,
            timeout,
            () => $"live stalled: {insertSeen.Count}/{liveInserts} ins, {updateSeen.Count}/{liveUpdates} upd",
            2,
            Observe);
        feed.Changed -= Observe;
        var samples = insertSeen.Select(kv => Stats.Ms(insertIssued[kv.Key], kv.Value))
            .Concat(updateSeen.Select(kv => Stats.Ms(updateIssued[kv.Key], kv.Value)))
            .ToList();
        var lastSeen = insertSeen.Values.Concat(updateSeen.Values).Max();
        return Stats.Latency(
            "realtime",
            "live_query_e2e",
            samples,
            Stats.Ms(started, lastSeen),
            liveInserts + liveUpdates,
            "events",
            new Dictionary<string, JsonNode?> { ["inserts"] = liveInserts, ["updates"] = liveUpdates });
    }

    private async Task<FeatureBenchRow> LiveOptimisticAsync()
    {
        var count = env.W("realtime", "liveOptimistic");
        var category = $"opt_{env.Slug}_{env.RunTag}";
        await using var live = _db.Live();
        using var feed = live.Query<Article>("articles", q => q.WhereEq("category", category).Limit(500));
        await WaitLiveAsync(() => feed.Current.Status, Timeout, "optimistic live");
        var samples = new List<double>(count);
        var visible = new List<double>(count);
        var started = Stopwatch.GetTimestamp();
        for (var i = 0; i < count; i++)
        {
            var t0 = Stopwatch.GetTimestamp();
            var pending = feed.InsertAsync(Make(i, category, $"opt-{i}"));
            var title = $"opt-{i}";
            if (feed.Current.Items.Any(row => row.Data.Title == title))
            {
                visible.Add(Stats.Ms(t0));
            }
            Ok.LiveMut(await pending, $"optimistic insert {i}");
            samples.Add(Stats.Ms(t0));
        }
        var wall = Stats.Ms(started);
        Ok.Check(feed.Current.Items.Count(row => row.Data.Title.StartsWith("opt-", StringComparison.Ordinal)) == count, "optimistic rows missing after settle");
        return Stats.Latency(
            "realtime",
            "live_optimistic_mutate",
            samples,
            wall,
            count,
            "muts",
            new Dictionary<string, JsonNode?> { ["optimisticVisible"] = visible.Count, ["optimisticP50Ms"] = Stats.P50(visible) });
    }

    private async Task<FeatureBenchRow> LiveFanoutAsync()
    {
        var subs = env.W("realtime", "liveFanoutSubs");
        var writes = env.W("realtime", "liveFanoutWrites");
        var timeout = Timeout;
        var category = $"fanout_{env.Slug}_{env.RunTag}";
        var issued = new ConcurrentDictionary<int, long>();
        var seen = new ConcurrentDictionary<(int Sub, int Write), long>();
        var sessions = new List<LiveClient>(subs);
        var feeds = new List<LiveQuery<Article>>(subs);
        var observers = new List<Action>(subs);
        try
        {
            for (var s = 0; s < subs; s++)
            {
                var session = _db.Live();
                sessions.Add(session);
                var feed = session.Query<Article>("articles", q => q.WhereEq("category", category).Limit(500));
                feeds.Add(feed);
                var subIndex = s;
                void Observe()
                {
                    var t = Stopwatch.GetTimestamp();
                    foreach (var row in feed.Current.Items)
                    {
                        if (row.Data.Title.StartsWith("fan-", StringComparison.Ordinal)
                            && int.TryParse(row.Data.Title.AsSpan(4), out var w)
                            && issued.ContainsKey(w))
                        {
                            seen.TryAdd((subIndex, w), t);
                        }
                    }
                }
                feed.Changed += Observe;
                observers.Add(Observe);
            }
            foreach (var feed in feeds)
            {
                await WaitLiveAsync(() => feed.Current.Status, timeout, "fanout subscriber");
            }
            var started = Stopwatch.GetTimestamp();
            for (var w = 0; w < writes; w++)
            {
                issued[w] = Stopwatch.GetTimestamp();
                Ok.Doc(await _articles.InsertAsync(Make(w, category, $"fan-{w}")), $"fanout write {w}");
            }
            var expected = subs * writes;
            await Wait.UntilAsync(
                () => seen.Count >= expected,
                timeout,
                () => $"fanout stalled at {seen.Count}/{expected} deliveries",
                2,
                () =>
                {
                    foreach (var observe in observers)
                    {
                        observe();
                    }
                });
            var samples = seen.Select(kv => Stats.Ms(issued[kv.Key.Write], kv.Value)).ToList();
            var last = seen.Values.Max();
            return Stats.Latency(
                "realtime",
                "live_fanout",
                samples,
                Stats.Ms(started, last),
                expected,
                "deliveries",
                new Dictionary<string, JsonNode?> { ["subs"] = subs, ["writes"] = writes });
        }
        finally
        {
            for (var s = 0; s < feeds.Count; s++)
            {
                feeds[s].Changed -= observers[s];
                feeds[s].Dispose();
            }
            foreach (var session in sessions)
            {
                await session.DisposeAsync();
            }
        }
    }

    private async Task<FeatureBenchRow> LiveAggSearchAsync()
    {
        var writes = env.W("realtime", "liveFanoutWrites");
        var timeout = Timeout;
        var category = $"aggsearch_{env.Slug}_{env.RunTag}";
        var token = Fixtures.RandomWord(12);
        await using var live = _db.Live();
        using var agg = live.Aggregate("bench_agg", "articles", a => a.Where("category", category).GroupBy("category").Count("docs"));
        using var search = live.Search<Article>(
            "bench_search",
            "articles",
            new SearchRequest(token, Limit: Math.Max(50, writes * 2), Where: Filter.Eq("category", category)));
        await WaitLiveAsync(() => agg.Current.Status, timeout, "live aggregate");
        await WaitLiveAsync(() => search.Current.Status, timeout, "live search");
        var aggSamples = new List<double>(writes);
        var searchSamples = new List<double>(writes);
        var started = Stopwatch.GetTimestamp();
        for (var w = 0; w < writes; w++)
        {
            var expectedCount = w + 1;
            var t0 = Stopwatch.GetTimestamp();
            var doc = Ok.Doc(
                await _articles.InsertAsync(Make(w, category, $"Live {token} aggregate search {w}")),
                $"agg/search write {w}");
            long aggAt = 0;
            long searchAt = 0;
            await Wait.UntilAsync(
                () => aggAt != 0 && searchAt != 0,
                timeout,
                () => $"live agg/search stalled at write {w}: count {Ok.LiveAgg(agg.Current, "docs")}, search hit {searchAt != 0}",
                1,
                () =>
                {
                    var t = Stopwatch.GetTimestamp();
                    if (aggAt == 0 && Ok.LiveAgg(agg.Current, "docs") >= expectedCount)
                    {
                        aggAt = t;
                    }
                    if (searchAt == 0 && Ok.LiveSearch(search.Current, doc.Id))
                    {
                        searchAt = t;
                    }
                });
            aggSamples.Add(Stats.Ms(t0, aggAt));
            searchSamples.Add(Stats.Ms(t0, searchAt));
        }
        var wall = Stats.Ms(started);
        Ok.Check(Ok.LiveAgg(agg.Current, "docs") == writes, $"live aggregate ended at {Ok.LiveAgg(agg.Current, "docs")}, expected {writes}");
        return Stats.Latency(
            "realtime",
            "live_agg_search",
            [.. aggSamples, .. searchSamples],
            wall,
            writes * 2L,
            "events",
            new Dictionary<string, JsonNode?>
            {
                ["writes"] = writes,
                ["aggP50Ms"] = Stats.P50(aggSamples),
                ["searchP50Ms"] = Stats.P50(searchSamples),
            });
    }
}
