using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using TerraScale.Sdk;

namespace TerraScaleFeatureBench;

public sealed partial class DocBench(BenchEnv env, BenchRunner runner, TerraScaleClient client)
{
    private readonly List<string> _ids = [];
    private readonly List<string> _authorIds = [];
    private DatabaseClient _db = null!;
    private CollectionClient<Author> _authors = null!;
    private CollectionClient<Article> _articles = null!;
    private CollectionClient<ScratchDoc> _scratch = null!;
    private bool _bulkTempSeeded;

    private string BulkTempCategory => $"bulk_temp_{env.Slug}_{env.RunTag}";

    private string AuthorAt(int i) => _authorIds[i % _authorIds.Count];

    public async Task RunAsync()
    {
        _db = client.Database(env.ProjectId, env.MainDb);
        _authors = _db.Collection<Author>();
        _articles = _db.Collection<Article>();
        _scratch = _db.Collection<ScratchDoc>();
        var ready = await runner.SetupAsync("doc_api", "doc_setup", async () =>
        {
            Ok.CollectionOrExists(await _authors.CreateCollectionAsync(Fixtures.AuthorsSchema()), "create authors");
            Ok.CollectionOrExists(await _articles.CreateCollectionAsync(Fixtures.ArticlesSchema()), "create articles");
            Ok.CollectionOrExists(await _db.CreateCollectionAsync("scratch", CollectionMode.Schemaless), "create scratch");
            for (var i = 0; i < 8; i++)
            {
                var created = Ok.Doc(
                    await _authors.InsertAsync(new Author($"Author {i}", $"author-{env.Slug}-{env.RunTag}-{i}@example.com", i % 2 == 0 ? "gru" : "fra")),
                    $"seed author {i}");
                _authorIds.Add(created.Id);
            }
            for (var i = 0; i < 10; i++)
            {
                Ok.Page(await _articles.Query().WhereEq("category", "warmup").Limit(1).RunAsync(), "warmup");
            }
        });
        if (!ready)
        {
            return;
        }

        await runner.RunSafeAsync("doc_api", "doc_insert", DocInsertAsync);
        await runner.RunSafeAsync("doc_api", "doc_get_include", DocGetIncludeAsync);
        await runner.RunSafeAsync("doc_api", "doc_update_cas", DocUpdateCasAsync);
        await runner.RunSafeAsync("doc_api", "doc_cas_contention", DocCasContentionAsync);
        await runner.RunSafeAsync("doc_api", "doc_constraints", DocConstraintsAsync);
        await runner.RunSafeAsync("doc_api", "doc_large_select", DocLargeSelectAsync);
        await runner.RunSafeAsync("doc_api", "doc_upsert_delete", DocUpsertDeleteAsync);
        await runner.RunSafeAsync("doc_api", "doc_concurrent_rw", DocConcurrentRwAsync);
        await runner.RunSafeAsync("doc_api", "bulk_insert", BulkInsertAsync);
        await runner.RunSafeAsync("doc_api", "bulk_update", BulkUpdateAsync);
        await runner.RunSafeAsync("doc_api", "bulk_delete", BulkDeleteAsync);
        await runner.RunSafeAsync("doc_api", "collection_export", CollectionExportAsync);
        await runner.RunSafeAsync("doc_api", "schema_evolve", SchemaEvolveAsync);
        await runner.RunSafeAsync("query_search", "query_filtered_sort", QueryFilteredSortAsync);
        await runner.RunSafeAsync("query_search", "query_complex_filters", QueryComplexFiltersAsync);
        await runner.RunSafeAsync("query_search", "query_cursor_stream", QueryCursorStreamAsync);
        await runner.RunSafeAsync("query_search", "search_bm25", SearchBm25Async);
        await runner.RunSafeAsync("query_search", "aggregate_groupby", AggregateGroupByAsync);
        await runner.RunSafeAsync("transactions", "tx_multi_collection", TxMultiCollectionAsync);
    }

    private void RequireIds(int minimum, string label) =>
        Ok.Check(_ids.Count >= minimum, $"{label} needs {minimum} seeded articles from doc_insert, have {_ids.Count}");

    private async Task<FeatureBenchRow> DocInsertAsync()
    {
        var count = env.W("docs", "insert");
        await BenchRunner.WarmAsync(BenchRunner.WarmupRuns, async k =>
            Ok.Doc(await _articles.InsertAsync(Fixtures.MakeArticle(k, AuthorAt(k), env.Categories, "warmup")), $"warm insert {k}"));
        var samples = new List<double>(count);
        for (var i = 0; i < count; i++)
        {
            var docInput = Fixtures.MakeArticle(i, AuthorAt(i), env.Categories);
            var t0 = Stopwatch.GetTimestamp();
            var doc = Ok.Doc(await _articles.InsertAsync(docInput), $"insert {i}");
            samples.Add(Stats.Ms(t0));
            _ids.Add(doc.Id);
        }
        return Stats.Latency("doc_api", "doc_insert", samples, samples.Sum(), count, "docs");
    }

    private async Task<FeatureBenchRow> DocGetIncludeAsync()
    {
        RequireIds(1, "doc_get_include");
        var count = env.W("docs", "getInclude");
        await BenchRunner.WarmAsync(BenchRunner.WarmupRuns, async k =>
            Ok.Doc(await _articles.GetAsync(_ids[k % _ids.Count], ["author"]), $"warm get {k}"));
        var samples = new List<double>(count);
        for (var i = 0; i < count; i++)
        {
            var id = _ids[i % _ids.Count];
            var t0 = Stopwatch.GetTimestamp();
            var doc = Ok.Doc(await _articles.GetAsync(id, ["author"]), $"get {id}");
            samples.Add(Stats.Ms(t0));
            Ok.Check(doc.Id == id, $"get returned {doc.Id} for {id}");
            Ok.Check(doc.RawData.ContainsKey("author"), $"get {id} missing included author");
        }
        return Stats.Latency("doc_api", "doc_get_include", samples, samples.Sum(), count, "reads");
    }

    private async Task<FeatureBenchRow> DocUpdateCasAsync()
    {
        RequireIds(1, "doc_update_cas");
        var count = env.W("docs", "updateCas");
        await BenchRunner.WarmAsync(BenchRunner.WarmupRuns, async k =>
        {
            var id = _ids[(count + k) % _ids.Count];
            var current = Ok.Doc(await _articles.GetAsync(id), $"warm get before cas {id}");
            Ok.Doc(
                await _articles.UpdateAsync(
                    id,
                    new JsonObject { ["views"] = 1000 + count + k },
                    new UpdateOptions { ExpectedUpdatedAt = current.UpdatedAt, Unset = ["rating"] }),
                $"warm update cas {id}");
        });
        var samples = new List<double>(count);
        double timedMs = 0;
        for (var i = 0; i < count; i++)
        {
            var id = _ids[i % _ids.Count];
            var current = Ok.Doc(await _articles.GetAsync(id), $"get before cas {id}");
            var t0 = Stopwatch.GetTimestamp();
            var updated = Ok.Doc(
                await _articles.UpdateAsync(
                    id,
                    new JsonObject { ["views"] = 1000 + i },
                    new UpdateOptions { ExpectedUpdatedAt = current.UpdatedAt, Unset = ["rating"] }),
                $"update cas {id}");
            var ms = Stats.Ms(t0);
            samples.Add(ms);
            timedMs += ms;
            Ok.Check(updated.Data.Views == 1000 + i && updated.Data.Rating is null, $"cas update {id}");
        }
        return Stats.Latency("doc_api", "doc_update_cas", samples, timedMs, count, "updates");
    }

    private async Task<FeatureBenchRow> DocCasContentionAsync()
    {
        var workers = env.W("docs", "casContentionWorkers");
        var total = env.W("docs", "casContentionOps");
        var counters = _db.Collection<CounterDoc>();
        var counterId = $"cas_counter_{env.Slug}_{env.RunTag}";
        Ok.Doc(await counters.UpsertAsync(counterId, new CounterDoc("counter", 0)), "seed cas counter");
        var samples = new ConcurrentBag<double>();
        var retries = 0;
        var remaining = total;
        var started = Stopwatch.GetTimestamp();
        var tasks = Enumerable.Range(0, workers).Select(worker => Task.Run(async () =>
        {
            while (Interlocked.Decrement(ref remaining) >= 0)
            {
                var t0 = Stopwatch.GetTimestamp();
                for (var attempt = 0; ; attempt++)
                {
                    Ok.Check(attempt < 500, "cas contention exhausted 500 retries");
                    var current = Ok.Doc(await counters.GetAsync(counterId), "cas get");
                    var saved = Ok.ConflictOrDoc(
                        await counters.UpdateAsync(
                            counterId,
                            new JsonObject { ["count"] = current.Data.Count + 1 },
                            new UpdateOptions { ExpectedUpdatedAt = current.UpdatedAt }),
                        "cas increment");
                    if (saved is not null)
                    {
                        break;
                    }
                    Interlocked.Increment(ref retries);
                }
                samples.Add(Stats.Ms(t0));
            }
        }));
        await Task.WhenAll(tasks);
        var wall = Stats.Ms(started);
        var final = Ok.Doc(await counters.GetAsync(counterId), "cas final get");
        Ok.Check(final.Data.Count == total, $"cas counter ended at {final.Data.Count}, expected {total}");
        return Stats.Latency(
            "doc_api",
            "doc_cas_contention",
            samples,
            wall,
            total,
            "increments",
            new Dictionary<string, JsonNode?> { ["workers"] = workers, ["retries"] = retries, ["finalCount"] = final.Data.Count });
    }

    private async Task<FeatureBenchRow> DocConstraintsAsync()
    {
        var perKind = Math.Max(1, env.W("docs", "upsertDelete") / 6);
        var dupEmail = $"unique-{env.Slug}-{env.RunTag}@example.com";
        Ok.Doc(await _authors.InsertAsync(new Author("Unique Owner", dupEmail, "gru")), "seed unique author");
        await BenchRunner.WarmAsync(BenchRunner.WarmupRuns, async k =>
        {
            Ok.ExpectErrorCode(
                await _authors.InsertAsync(new Author($"Warm Dup {k}", dupEmail, "fra")),
                ApiErrorCodes.UniqueViolation,
                $"warm unique violation {k}");
            Ok.ExpectErrorCode(
                await _articles.InsertAsync(Fixtures.MakeArticle(k, $"missing_warm_{env.RunTag}_{k}", env.Categories, "fk_probe")),
                ApiErrorCodes.ForeignKeyViolation,
                $"warm fk violation {k}");
        });
        var uniqueSamples = new List<double>(perKind);
        var fkSamples = new List<double>(perKind);
        for (var i = 0; i < perKind; i++)
        {
            var dupAuthor = new Author($"Dup {i}", dupEmail, "fra");
            var t0 = Stopwatch.GetTimestamp();
            var uniqueOutcome = await _authors.InsertAsync(dupAuthor);
            uniqueSamples.Add(Stats.Ms(t0));
            var unique = Ok.ExpectErrorCode(uniqueOutcome, ApiErrorCodes.UniqueViolation, $"unique violation {i}");
            Ok.Check(unique.StatusCode is >= 400 and < 500, $"unique violation status {unique.StatusCode}");
            var orphanArticle = Fixtures.MakeArticle(i, $"missing_author_{env.RunTag}_{i}", env.Categories, "fk_probe");
            var t1 = Stopwatch.GetTimestamp();
            var fkOutcome = await _articles.InsertAsync(orphanArticle);
            fkSamples.Add(Stats.Ms(t1));
            var fk = Ok.ExpectErrorCode(fkOutcome, ApiErrorCodes.ForeignKeyViolation, $"foreign key violation {i}");
            Ok.Check(fk.StatusCode is >= 400 and < 500, $"fk violation status {fk.StatusCode}");
        }
        var totalMs = uniqueSamples.Sum() + fkSamples.Sum();
        var leaked = Ok.Count(await _articles.CountAsync(Filter.Eq("category", "fk_probe")), "count fk probes");
        Ok.Check(leaked == 0, $"{leaked} fk-violating articles were persisted");
        return Stats.Latency(
            "doc_api",
            "doc_constraints",
            [.. uniqueSamples, .. fkSamples],
            totalMs,
            perKind * 2L,
            "rejects",
            new Dictionary<string, JsonNode?>
            {
                ["uniqueViolations"] = uniqueSamples.Count,
                ["foreignKeyViolations"] = fkSamples.Count,
                ["uniqueP50Ms"] = Stats.P50(uniqueSamples),
                ["foreignKeyP50Ms"] = Stats.P50(fkSamples),
            });
    }

    private async Task<FeatureBenchRow> DocLargeSelectAsync()
    {
        var targetBytes = env.W("docs", "largeDocBytes");
        var runs = env.W("docs", "largeDocRuns");
        var large = _db.Collection<LargeDoc>();
        var tag = $"large_{env.Slug}_{env.RunTag}";
        var docInput = Fixtures.MakeLargeDoc(tag, targetBytes);
        var expectedSections = docInput.Sections?.Count ?? 0;
        var ti = Stopwatch.GetTimestamp();
        var created = Ok.Doc(await large.InsertAsync(docInput), "insert large doc");
        var insertMs = Stats.Ms(ti);
        var selectOptions = new GetDocumentOptions(Select: ["kind", "tag"]);
        await BenchRunner.WarmAsync(BenchRunner.WarmupRuns, async k =>
        {
            Ok.Doc(await large.GetAsync(created.Id), $"warm large full get {k}");
            Ok.Doc(await large.GetAsync(created.Id, selectOptions), $"warm large select get {k}");
        });
        var fullSamples = new List<double>(runs);
        var selectSamples = new List<double>(runs);
        TypedDocument<LargeDoc>? lastFull = null;
        TypedDocument<LargeDoc>? lastProjected = null;
        for (var r = 0; r < runs; r++)
        {
            var t0 = Stopwatch.GetTimestamp();
            var full = Ok.Doc(await large.GetAsync(created.Id), $"large full get {r}");
            fullSamples.Add(Stats.Ms(t0));
            Ok.Check(full.Data.Sections is { Count: > 0 } && full.Data.Sections.Count == expectedSections, $"large full get {r} section count");
            var t1 = Stopwatch.GetTimestamp();
            var projected = Ok.Doc(await large.GetAsync(created.Id, selectOptions), $"large select get {r}");
            selectSamples.Add(Stats.Ms(t1));
            Ok.Check(projected.Data.Tag == tag && projected.Data.Sections is null or { Count: 0 }, $"select projection {r} returned sections");
            lastFull = full;
            lastProjected = projected;
        }
        var fullBytes = RawBytes(lastFull!.RawData);
        var selectBytes = RawBytes(lastProjected!.RawData);
        Ok.Check(!lastProjected.RawData.ContainsKey("sections"), "select projection returned sections in raw payload");
        Ok.Check(fullBytes >= targetBytes, $"large doc only {fullBytes} bytes, expected >= {targetBytes}");
        var fullMean = Stats.Mean(fullSamples);
        var selectMean = Stats.Mean(selectSamples);
        return Stats.Latency(
            "doc_api",
            "doc_large_select",
            fullSamples,
            fullSamples.Sum(),
            runs,
            "reads",
            new Dictionary<string, JsonNode?>
            {
                ["docBytes"] = fullBytes,
                ["selectBytes"] = selectBytes,
                ["insertMs"] = Stats.Round(insertMs),
                ["selectP50Ms"] = Stats.P50(selectSamples),
                ["selectMeanMs"] = selectMean,
                ["fullVsSelect"] = Stats.Round(fullMean / Math.Max(selectMean, 1e-6), 2),
            },
            fullBytes * runs);
    }

    private static long RawBytes(IReadOnlyDictionary<string, System.Text.Json.JsonElement> raw) =>
        raw.Sum(static kv => (long)System.Text.Encoding.UTF8.GetByteCount(kv.Value.GetRawText()) + kv.Key.Length + 4);

    private async Task<FeatureBenchRow> DocUpsertDeleteAsync()
    {
        var count = env.W("docs", "upsertDelete");
        await BenchRunner.WarmAsync(BenchRunner.WarmupRuns, async k =>
        {
            var docId = $"upsert_warm_{env.Slug}_{k}";
            var upserted = Ok.Doc(
                await _articles.UpsertAsync(docId, Fixtures.MakeArticle(count + k, AuthorAt(count + k), env.Categories, "ephemeral")),
                $"warm upsert {k}");
            Ok.Deleted(await _articles.DeleteAsync(docId, upserted.UpdatedAt), $"warm delete {k}");
        });
        var samples = new List<double>(count);
        for (var i = 0; i < count; i++)
        {
            var docId = $"upsert_{env.Slug}_{i}";
            var docInput = Fixtures.MakeArticle(i, AuthorAt(i), env.Categories, "ephemeral");
            var t0 = Stopwatch.GetTimestamp();
            var upserted = Ok.Doc(await _articles.UpsertAsync(docId, docInput), $"upsert {i}");
            Ok.Deleted(await _articles.DeleteAsync(docId, upserted.UpdatedAt), $"delete {i}");
            samples.Add(Stats.Ms(t0));
        }
        return Stats.Latency("doc_api", "doc_upsert_delete", samples, samples.Sum(), count, "cycles");
    }

    private async Task<FeatureBenchRow> DocConcurrentRwAsync()
    {
        var workers = env.W("docs", "concurrentWorkers");
        var total = env.W("docs", "concurrentTotal");
        RequireIds(workers, "doc_concurrent_rw");
        var owned = Enumerable.Range(0, workers)
            .Select(w => _ids.Where((_, idx) => idx % workers == w).ToArray())
            .ToArray();
        var samples = new ConcurrentBag<double>();
        var reads = 0;
        var writes = 0;
        var started = Stopwatch.GetTimestamp();
        var tasks = Enumerable.Range(0, workers).Select(w => Task.Run(async () =>
        {
            var mine = owned[w];
            var local = 0;
            for (var op = w; op < total; op += workers)
            {
                var id = mine[local % mine.Length];
                var t0 = Stopwatch.GetTimestamp();
                if (local % 2 == 0)
                {
                    Ok.Doc(await _articles.GetAsync(id), $"concurrent get {id}");
                    Interlocked.Increment(ref reads);
                }
                else
                {
                    Ok.Doc(await _articles.UpdateAsync(id, new JsonObject { ["views"] = 5000 + op }), $"concurrent update {id}");
                    Interlocked.Increment(ref writes);
                }
                samples.Add(Stats.Ms(t0));
                local++;
            }
        }));
        await Task.WhenAll(tasks);
        var wall = Stats.Ms(started);
        Ok.Check(reads + writes == total, $"concurrent ops {reads + writes} != {total}");
        return Stats.Latency(
            "doc_api",
            "doc_concurrent_rw",
            samples,
            wall,
            total,
            "ops",
            new Dictionary<string, JsonNode?> { ["workers"] = workers, ["reads"] = reads, ["writes"] = writes });
    }
}
