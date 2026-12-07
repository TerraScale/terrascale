using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using TerraScale.Sdk;

namespace TerraScaleBench;

public sealed class MicroBench(BenchEnv env)
{
    private readonly JsonObject _manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(env.Fixtures, "manifest.json")))!.AsObject();

    public async Task<List<BenchResult>> RunAsync()
    {
        var plan = new (string Name, Func<Task<BenchResult>> Run)[]
        {
            ("micro_sse_parse", SseParseAsync),
            ("micro_live_patch", LivePatchAsync),
            ("micro_aggregate_diff", AggregateDiffAsync),
            ("micro_bookmark_observe", () => Task.FromResult(BookmarkObserve())),
            ("micro_query_build", () => Task.FromResult(QueryBuild())),
        };
        var results = new List<BenchResult>();
        foreach (var (name, run) in plan)
        {
            if (!env.Wants(name))
            {
                continue;
            }
            try
            {
                var result = await run();
                var mb = result.MbPerSec is { } m ? $"  {m} MB/s" : string.Empty;
                Emitter.Log($"  {name,-22} {result.OpsPerSec,12} {result.Unit}/s{mb}");
                results.Add(result);
            }
            catch (Exception ex) when (ex is SdkCallFailed or InvalidOperationException or TimeoutException)
            {
                Emitter.Log($"  {name,-22} FAILED {ex.Message}");
                results.Add(Stats.Failed(name, "micro", ex));
            }
        }
        return results;
    }

    private string Fixture(string section, string key) => _manifest[section]![key]!.GetValue<string>();

    private int FixtureInt(string section, string key) => _manifest[section]![key]!.GetValue<int>();

    private static DatabaseClient FakeDatabase(Func<HttpRequestMessage, byte[]?> route, int chunk, out TerraScaleClient client)
    {
        client = new TerraScaleClient(new Uri("http://bench.invalid"), new FixtureHandler(route, chunk), "tsk_bench", disposeHandler: true);
        return client.Database("proj_bench", "benchdb");
    }

    private static bool IsLive(HttpRequestMessage request) =>
        request.Method == HttpMethod.Post && request.RequestUri is { } uri && uri.AbsolutePath.EndsWith("/live", StringComparison.Ordinal);

    private async Task<(int Events, int Documents, double Ms)> SseOnceAsync(byte[] bytes, int chunk)
    {
        var collection = Fixture("sse", "collection");
        var db = FakeDatabase(r => r.RequestUri is { } u && u.AbsolutePath.EndsWith("/events", StringComparison.Ordinal) ? bytes : null, chunk, out var client);
        using (client)
        {
            var started = Stopwatch.GetTimestamp();
            var options = new SubscribeOptions { Reconnect = false, IdleTimeout = Timeout.InfiniteTimeSpan };
            var subscription = Ok.Subscribed(await db.Collection<Item>(collection).SubscribeAsync(options), "subscribe");
            var events = 0;
            var documents = 0;
            await using (subscription)
            {
                await foreach (var change in subscription.ReadAllAsync())
                {
                    events++;
                    if (HasDocument(change))
                    {
                        documents++;
                    }
                }
            }
            return (events, documents, Stats.Ms(started));
        }
    }

    private static bool HasDocument(ChangeStreamEvent<Item> change) => change switch
    {
        CollectionChangeEvent<Item> received => received.Document is not null,
        ChangeResync => false,
    };

    private async Task<BenchResult> SseParseAsync()
    {
        var chunk = env.Micro("micro_sse_parse", "chunkBytes");
        var bytes = await File.ReadAllBytesAsync(Fixture("sse", "file"));
        await SseOnceAsync(bytes, chunk);
        var (events, documents, ms) = await SseOnceAsync(bytes, chunk);
        var frames = FixtureInt("sse", "frames");
        Ok.Check(events == frames, $"sse parse produced {events} events, expected {frames}");
        return Stats.Latency("micro_sse_parse", "micro", [], ms, events, "frames",
            new Dictionary<string, object> { ["bytes"] = bytes.Length, ["chunkBytes"] = chunk, ["documents"] = documents }, bytes.Length);
    }

    private static LiveSessionOptions FastSession() => new()
    {
        Debounce = TimeSpan.Zero,
        IdleTimeout = Timeout.InfiniteTimeSpan,
        MaxReconnectAttempts = 0,
    };

    private async Task<(double Ms, int Reads, int Rows)> LivePatchOnceAsync(byte[] bytes)
    {
        var db = FakeDatabase(r => IsLive(r) ? bytes : null, 16_384, out var client);
        using (client)
        {
            var done = new TaskCompletionSource<(long At, int Rows)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reads = 0;
            var started = Stopwatch.GetTimestamp();
            await using var live = db.Live(FastSession());
            using var feed = live.Query<Item>(Fixture("live", "query"), Fixture("live", "collection"));
            feed.Changed += () =>
            {
                var current = feed.Current;
                reads++;
                if (current.ById.ContainsKey("__end__"))
                {
                    done.TrySetResult((Stopwatch.GetTimestamp(), current.Items.Count));
                }
                else if (current.Status == LiveStatus.Error)
                {
                    done.TrySetException(new InvalidOperationException($"live patch errored: {current.Error?.Message}"));
                }
            };
            var (at, rows) = await done.Task.WaitAsync(TimeSpan.FromMinutes(2));
            return (Stats.Ms(started, at), reads, rows);
        }
    }

    private async Task<BenchResult> LivePatchAsync()
    {
        var bytes = await File.ReadAllBytesAsync(Fixture("live", "file"));
        await LivePatchOnceAsync(bytes);
        var (ms, reads, rows) = await LivePatchOnceAsync(bytes);
        var finalRows = FixtureInt("live", "finalRows");
        Ok.Check(rows == finalRows, $"live patch ended with {rows} rows, expected {finalRows}");
        return Stats.Latency("micro_live_patch", "micro", [], ms, FixtureInt("live", "deltas"), "deltas",
            new Dictionary<string, object>
            {
                ["rows"] = FixtureInt("live", "rows"),
                ["finalRows"] = rows,
                ["snapshotReads"] = reads,
                ["bytes"] = bytes.Length,
            },
            bytes.Length);
    }

    private async Task<(double Ms, int Reads)> AggregateOnceAsync(byte[] bytes)
    {
        var expectedRows = FixtureInt("aggregate", "rows");
        var db = FakeDatabase(r => IsLive(r) ? bytes : null, 16_384, out var client);
        using (client)
        {
            var done = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reads = 0;
            var started = Stopwatch.GetTimestamp();
            await using var live = db.Live(FastSession());
            using var agg = live.Aggregate(Fixture("aggregate", "query"), Fixture("aggregate", "collection"),
                a => a.GroupBy("category").Count("n").Sum("views", "v"));
            agg.Changed += () =>
            {
                var current = agg.Current;
                reads++;
                if (current.Rows.Count > 0
                    && current.Rows[0].TryGetValue("category", out var category)
                    && category.ValueKind == JsonValueKind.String
                    && category.ValueEquals("__end__"))
                {
                    if (current.Rows.Count == expectedRows)
                    {
                        done.TrySetResult(Stopwatch.GetTimestamp());
                    }
                    else
                    {
                        done.TrySetException(new InvalidOperationException($"aggregate frame had {current.Rows.Count} rows"));
                    }
                }
                else if (current.Status == LiveStatus.Error)
                {
                    done.TrySetException(new InvalidOperationException($"aggregate errored: {current.Error?.Message}"));
                }
            };
            var at = await done.Task.WaitAsync(TimeSpan.FromMinutes(2));
            return (Stats.Ms(started, at), reads);
        }
    }

    private async Task<BenchResult> AggregateDiffAsync()
    {
        var bytes = await File.ReadAllBytesAsync(Fixture("aggregate", "file"));
        await AggregateOnceAsync(bytes);
        var (ms, reads) = await AggregateOnceAsync(bytes);
        return Stats.Latency("micro_aggregate_diff", "micro", [], ms, FixtureInt("aggregate", "frames"), "frames",
            new Dictionary<string, object>
            {
                ["rowsPerFrame"] = FixtureInt("aggregate", "rows"),
                ["snapshotReads"] = reads,
                ["bytes"] = bytes.Length,
            },
            bytes.Length);
    }

    private static (double Ms, long Updates, string Final) BookmarkPass(string[] lines, int count)
    {
        CausalBookmark? current = null;
        long updates = 0;
        var started = Stopwatch.GetTimestamp();
        for (var i = 0; i < count; i++)
        {
            if (CausalBookmark.TryParse(lines[i % lines.Length], out var candidate)
                && (current is not { } latest || candidate.IsNewerThan(latest)))
            {
                current = candidate;
                updates++;
            }
        }
        return (Stats.Ms(started), updates, current?.Format() ?? string.Empty);
    }

    private BenchResult BookmarkObserve()
    {
        var lines = File.ReadAllLines(Fixture("bookmarks", "file")).Where(l => l.Length > 0).ToArray();
        var count = env.Micro("micro_bookmark_observe", "count");
        BookmarkPass(lines, count / 10);
        var (ms, updates, final) = BookmarkPass(lines, count);
        return Stats.Latency("micro_bookmark_observe", "micro", [], ms, count, "observations",
            new Dictionary<string, object> { ["updates"] = updates, ["final"] = final });
    }

    private (double Ms, long Bytes) QueryPass(int count)
    {
        using var client = new TerraScaleClient(new Uri("http://bench.invalid"), "tsk_bench");
        var items = client.Database("proj_bench", "benchdb").Collection<Item>(env.Collection);
        var typeInfo = (JsonTypeInfo<QueryRequest>)SdkJson.Options.GetTypeInfo(typeof(QueryRequest));
        var categories = Enumerable.Range(0, env.Categories).Select(i => $"cat-{i}").ToArray();
        long bytes = 0;
        var started = Stopwatch.GetTimestamp();
        for (var i = 0; i < count; i++)
        {
            var request = items.Query()
                .WhereEq("category", categories[i % categories.Length])
                .WhereGte("score", i % 50)
                .WhereLt("views", 900)
                .WhereIsNotNull("title")
                .SortByDesc("score")
                .SortBy("views")
                .Limit(20)
                .Offset(i % 3)
                .ToRequest();
            bytes += JsonSerializer.SerializeToUtf8Bytes(request, typeInfo).Length;
        }
        return (Stats.Ms(started), bytes);
    }

    private BenchResult QueryBuild()
    {
        var count = env.Micro("micro_query_build", "count");
        QueryPass(count / 10);
        var (ms, bytes) = QueryPass(count);
        return Stats.Latency("micro_query_build", "micro", [], ms, count, "queries",
            new Dictionary<string, object> { ["jsonBytes"] = bytes }, bytes);
    }
}
