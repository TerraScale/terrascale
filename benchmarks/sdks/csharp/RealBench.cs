using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using TerraScale.Sdk;

namespace TerraScaleBench;

public sealed class RealBench(BenchEnv env, DatabaseClient db)
{
    private readonly CollectionClient<Item> _items = db.Collection<Item>(env.Collection);
    private readonly List<string> _ids = [];

    public async Task<List<BenchResult>> RunAsync()
    {
        for (var i = 0; i < 20; i++)
        {
            Ok.Page(await _items.Query().WhereEq("category", "warmup").Limit(1).RunAsync(), "warmup query");
        }
        var plan = new (string Name, Func<Task<BenchResult>> Run)[]
        {
            ("crud_seq_insert", SeqInsertAsync),
            ("crud_seq_get", SeqGetAsync),
            ("crud_seq_update", SeqUpdateAsync),
            ("crud_concurrent_32", ConcurrentAsync),
            ("bulk_insert_250", BulkInsertAsync),
            ("query_filtered_sort", QueryAsync),
            ("cursor_stream_1000", CursorStreamAsync),
            ("live_e2e_delivery", LiveDeliveryAsync),
        };
        var results = new List<BenchResult>();
        foreach (var (name, run) in plan)
        {
            if (!env.Wants(name))
            {
                continue;
            }
            if (_ids.Count == 0 && name != "crud_seq_insert")
            {
                await SeedAsync();
            }
            try
            {
                var result = await run();
                Emitter.Log($"  {name,-22} {result.OpsPerSec,10} {result.Unit}/s  p50 {result.P50Ms}ms  p95 {result.P95Ms}ms");
                results.Add(result);
            }
            catch (Exception ex) when (ex is SdkCallFailed or InvalidOperationException or TimeoutException)
            {
                Emitter.Log($"  {name,-22} FAILED {ex.Message}");
                results.Add(Stats.Failed(name, "real", ex));
            }
        }
        return results;
    }

    private async Task SeedAsync()
    {
        for (var i = 0; i < 50; i++)
        {
            _ids.Add(Ok.Doc(await _items.InsertAsync(Items.Of(i, env.Categories)), "seed insert").Id);
        }
    }

    private async Task<BenchResult> SeqInsertAsync()
    {
        var count = env.Real("crud_seq_insert", "count");
        var samples = new List<double>(count);
        var started = Stopwatch.GetTimestamp();
        for (var i = 0; i < count; i++)
        {
            var t0 = Stopwatch.GetTimestamp();
            var doc = Ok.Doc(await _items.InsertAsync(Items.Of(i, env.Categories)), $"insert {i}");
            samples.Add(Stats.Ms(t0));
            _ids.Add(doc.Id);
        }
        return Stats.Latency("crud_seq_insert", "real", samples, Stats.Ms(started), count, "docs");
    }

    private async Task<BenchResult> SeqGetAsync()
    {
        var count = env.Real("crud_seq_get", "count");
        var samples = new List<double>(count);
        var started = Stopwatch.GetTimestamp();
        for (var i = 0; i < count; i++)
        {
            var id = _ids[i % _ids.Count];
            var t0 = Stopwatch.GetTimestamp();
            var doc = Ok.Doc(await _items.GetAsync(id), $"get {id}");
            samples.Add(Stats.Ms(t0));
            Ok.Check(doc.Id == id, $"get returned {doc.Id} for {id}");
        }
        return Stats.Latency("crud_seq_get", "real", samples, Stats.Ms(started), count, "reads");
    }

    private async Task<BenchResult> SeqUpdateAsync()
    {
        var count = env.Real("crud_seq_update", "count");
        var samples = new List<double>(count);
        var started = Stopwatch.GetTimestamp();
        for (var i = 0; i < count; i++)
        {
            var id = _ids[i % _ids.Count];
            var t0 = Stopwatch.GetTimestamp();
            var doc = Ok.Doc(
                await _items.UpdateAsync(id, new JsonObject { ["views"] = 1000 + i }, new UpdateOptions { Unset = ["tags"] }),
                $"update {id}");
            samples.Add(Stats.Ms(t0));
            Ok.Check(doc.Data.Views == 1000 + i && doc.Data.Tags is null, $"update {id} did not apply views/$unset");
        }
        return Stats.Latency("crud_seq_update", "real", samples, Stats.Ms(started), count, "updates");
    }

    private async Task<BenchResult> ConcurrentAsync()
    {
        var workers = env.Real("crud_concurrent_32", "workers");
        var perWorker = env.Real("crud_concurrent_32", "total") / workers;
        var samples = new ConcurrentBag<double>();
        var reads = 0;
        var writes = 0;
        var started = Stopwatch.GetTimestamp();
        var tasks = Enumerable.Range(0, workers).Select(w => Task.Run(async () =>
        {
            for (var j = 0; j < perWorker; j++)
            {
                var id = _ids[(w * perWorker + j) % _ids.Count];
                var t0 = Stopwatch.GetTimestamp();
                if (j % 2 == 0)
                {
                    Ok.Doc(await _items.GetAsync(id), $"concurrent get {id}");
                    Interlocked.Increment(ref reads);
                }
                else
                {
                    Ok.Doc(await _items.UpdateAsync(id, new JsonObject { ["views"] = 5000 + w * perWorker + j }), $"concurrent update {id}");
                    Interlocked.Increment(ref writes);
                }
                samples.Add(Stats.Ms(t0));
            }
        }));
        await Task.WhenAll(tasks);
        return Stats.Latency("crud_concurrent_32", "real", samples, Stats.Ms(started), workers * perWorker, "ops",
            new Dictionary<string, object> { ["workers"] = workers, ["reads"] = reads, ["writes"] = writes });
    }

    private async Task<BenchResult> BulkInsertAsync()
    {
        var batches = env.Real("bulk_insert_250", "batches");
        var batchSize = env.Real("bulk_insert_250", "batchSize");
        var samples = new List<double>(batches);
        var started = Stopwatch.GetTimestamp();
        for (var b = 0; b < batches; b++)
        {
            var docs = new Item[batchSize];
            for (var k = 0; k < batchSize; k++)
            {
                docs[k] = Items.Of(10_000 + b * batchSize + k, env.Categories, "bulk");
            }
            var t0 = Stopwatch.GetTimestamp();
            var outcome = await _items.BulkInsertAsync(docs);
            samples.Add(Stats.Ms(t0));
            var inserted = outcome.Match(
                r => r,
                f => throw new InvalidOperationException($"bulk batch {b}: {f.Code}: {f.Message}"));
            Ok.Check(inserted.Count == batchSize, $"bulk batch {b} inserted {inserted.Count}");
        }
        var totalMs = Stats.Ms(started);
        return Stats.Latency("bulk_insert_250", "real", samples, totalMs, batches * batchSize, "docs",
            new Dictionary<string, object>
            {
                ["batches"] = batches,
                ["batchSize"] = batchSize,
                ["msPerBatch"] = Math.Round(totalMs / batches, 3),
            });
    }

    private async Task<BenchResult> QueryAsync()
    {
        var count = env.Real("query_filtered_sort", "count");
        var limit = env.Real("query_filtered_sort", "limit");
        var samples = new List<double>(count);
        var rows = 0;
        var started = Stopwatch.GetTimestamp();
        for (var i = 0; i < count; i++)
        {
            var t0 = Stopwatch.GetTimestamp();
            var page = Ok.Page(
                await _items.Query()
                    .WhereEq("category", $"cat-{i % env.Categories}")
                    .WhereGte("score", i % 50)
                    .SortByDesc("score")
                    .Limit(limit)
                    .RunAsync(),
                $"query {i}");
            samples.Add(Stats.Ms(t0));
            rows += page.Items.Count;
            for (var k = 1; k < page.Items.Count; k++)
            {
                Ok.Check(page.Items[k - 1].Data.Score >= page.Items[k].Data.Score, $"query {i} not sorted desc");
            }
        }
        return Stats.Latency("query_filtered_sort", "real", samples, Stats.Ms(started), count, "queries",
            new Dictionary<string, object> { ["rows"] = rows });
    }

    private async Task<BenchResult> CursorStreamAsync()
    {
        var docs = env.Real("cursor_stream_1000", "docs");
        var limit = env.Real("cursor_stream_1000", "limit");
        var samples = new List<double>();
        var seen = 0;
        var pages = 0;
        var started = Stopwatch.GetTimestamp();
        var t0 = Stopwatch.GetTimestamp();
        await foreach (var outcome in _items.Query().WhereEq("category", "bulk").Limit(limit).IncludeTotal(false).StreamPagesAsync())
        {
            samples.Add(Stats.Ms(t0));
            seen += Ok.Page(outcome, $"stream page {pages}").Items.Count;
            pages++;
            t0 = Stopwatch.GetTimestamp();
        }
        var totalMs = Stats.Ms(started);
        Ok.Check(seen == docs, $"cursor stream saw {seen} docs, expected {docs}");
        return Stats.Latency("cursor_stream_1000", "real", samples, totalMs, seen, "docs",
            new Dictionary<string, object> { ["pages"] = pages, ["limit"] = limit });
    }

    private async Task<BenchResult> LiveDeliveryAsync()
    {
        var inserts = env.Real("live_e2e_delivery", "inserts");
        var updates = env.Real("live_e2e_delivery", "updates");
        var timeout = TimeSpan.FromMilliseconds(env.Real("live_e2e_delivery", "timeoutMs"));
        var insertIssued = new ConcurrentDictionary<int, long>();
        var insertSeen = new ConcurrentDictionary<int, long>();
        var updateIssued = new ConcurrentDictionary<int, long>();
        var updateSeen = new ConcurrentDictionary<int, long>();
        await using var live = db.Live();
        using var feed = live.Query<Item>(env.Collection, q => q.WhereEq("category", "live").Limit(500));
        void Observe()
        {
            var t = Stopwatch.GetTimestamp();
            foreach (var row in feed.Current.Items)
            {
                if (!row.Data.Title.StartsWith("live-", StringComparison.Ordinal) || !int.TryParse(row.Data.Title.AsSpan(5), out var index))
                {
                    continue;
                }
                if (insertIssued.ContainsKey(index))
                {
                    insertSeen.TryAdd(index, t);
                }
                var marker = (int)(row.Data.Views ?? 0) - 50_000;
                if (marker >= 0 && updateIssued.ContainsKey(marker))
                {
                    updateSeen.TryAdd(marker, t);
                }
            }
        }
        feed.Changed += Observe;
        var ready = Stopwatch.GetTimestamp();
        while (feed.Current.Status != LiveStatus.Live)
        {
            if (Stopwatch.GetElapsedTime(ready) > timeout)
            {
                throw new TimeoutException($"live query never became live (status {feed.Current.Status})");
            }
            await Task.Delay(5);
        }
        var ids = new List<string>(inserts);
        var started = Stopwatch.GetTimestamp();
        for (var i = 0; i < inserts; i++)
        {
            insertIssued[i] = Stopwatch.GetTimestamp();
            var doc = Ok.Doc(await _items.InsertAsync(Items.Of(i, env.Categories, "live") with { Title = $"live-{i}", Views = 0 }), $"live insert {i}");
            ids.Add(doc.Id);
        }
        for (var i = 0; i < updates; i++)
        {
            updateIssued[i] = Stopwatch.GetTimestamp();
            Ok.Doc(await _items.UpdateAsync(ids[i % ids.Count], new JsonObject { ["views"] = 50_000 + i }), $"live update {i}");
        }
        var deadline = Stopwatch.GetTimestamp();
        while (insertSeen.Count < inserts || updateSeen.Count < updates)
        {
            if (Stopwatch.GetElapsedTime(deadline) > timeout)
            {
                throw new TimeoutException($"live delivery stalled: {insertSeen.Count}/{inserts} inserts, {updateSeen.Count}/{updates} updates");
            }
            await Task.Delay(2);
            Observe();
        }
        feed.Changed -= Observe;
        var samples = insertSeen.Select(kv => Stats.Ms(insertIssued[kv.Key], kv.Value))
            .Concat(updateSeen.Select(kv => Stats.Ms(updateIssued[kv.Key], kv.Value)))
            .ToList();
        var lastSeen = insertSeen.Values.Concat(updateSeen.Values).Max();
        return Stats.Latency("live_e2e_delivery", "real", samples, Stats.Ms(started, lastSeen), inserts + updates, "events",
            new Dictionary<string, object> { ["inserts"] = inserts, ["updates"] = updates, ["debounceMs"] = 16 });
    }
}
