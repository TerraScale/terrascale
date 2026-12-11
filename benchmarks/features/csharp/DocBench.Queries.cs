using System.Diagnostics;
using System.Text.Json.Nodes;
using TerraScale.Sdk;

namespace TerraScaleFeatureBench;

public sealed partial class DocBench
{
    private async Task<FeatureBenchRow> BulkInsertAsync()
    {
        var batches = env.W("docs", "bulkBatches");
        var batchSize = env.W("docs", "bulkBatchSize");
        var warmBatchSize = Math.Min(batchSize, 16);
        await BenchRunner.WarmAsync(2, async k =>
        {
            var warmDocs = new Article[warmBatchSize];
            for (var j = 0; j < warmBatchSize; j++)
            {
                warmDocs[j] = Fixtures.MakeArticle(5_000 + k * warmBatchSize + j, AuthorAt(j), env.Categories, "warmup");
            }
            Ok.BulkInsertTyped(await _articles.BulkInsertAsync(warmDocs), $"warm bulkInsert {k}");
        });
        var samples = new List<double>(batches);
        for (var b = 0; b < batches; b++)
        {
            var docs = new Article[batchSize];
            for (var k = 0; k < batchSize; k++)
            {
                docs[k] = Fixtures.MakeArticle(10_000 + b * batchSize + k, AuthorAt(k), env.Categories, "bulk");
            }
            var t0 = Stopwatch.GetTimestamp();
            var inserted = Ok.BulkInsertTyped(await _articles.BulkInsertAsync(docs), $"bulkInsert {b}");
            samples.Add(Stats.Ms(t0));
            Ok.Check(inserted.Count == batchSize, $"bulkInsert batch {b} count");
        }
        return Stats.Latency(
            "doc_api",
            "bulk_insert",
            samples,
            samples.Sum(),
            batches * batchSize,
            "docs",
            new Dictionary<string, JsonNode?> { ["batches"] = batches, ["batchSize"] = batchSize });
    }

    private async Task<int> EnsureBulkTempAsync()
    {
        var count = env.W("docs", "bulkUpdateDeleteCount");
        if (_bulkTempSeeded)
        {
            return count;
        }
        var docs = new Article[count];
        for (var k = 0; k < count; k++)
        {
            docs[k] = Fixtures.MakeArticle(20_000 + k, AuthorAt(k), env.Categories, BulkTempCategory);
        }
        Ok.BulkInsertTyped(await _articles.BulkInsertAsync(docs), "seed bulk_temp");
        _bulkTempSeeded = true;
        return count;
    }

    private async Task<FeatureBenchRow> BulkUpdateAsync()
    {
        var count = await EnsureBulkTempAsync();
        var t0 = Stopwatch.GetTimestamp();
        var updated = Ok.BulkWrite(
            await _articles.BulkUpdateAsync(Filter.Eq("category", BulkTempCategory), new JsonObject { ["views"] = 777 }),
            "bulkUpdate");
        var ms = Stats.Ms(t0);
        Ok.Check(updated.Affected == count, $"bulkUpdate affected {updated.Affected}, expected {count}");
        var verified = Ok.Count(
            await _articles.CountAsync(Filter.And(Filter.Eq("category", BulkTempCategory), Filter.Eq("views", 777))),
            "count bulk updated");
        Ok.Check(verified == count, $"bulkUpdate visible on {verified}/{count} docs");
        return Stats.Latency(
            "doc_api",
            "bulk_update",
            [ms],
            ms,
            count,
            "docs",
            new Dictionary<string, JsonNode?> { ["matched"] = updated.Matched, ["affected"] = updated.Affected });
    }

    private async Task<FeatureBenchRow> BulkDeleteAsync()
    {
        var count = await EnsureBulkTempAsync();
        var t0 = Stopwatch.GetTimestamp();
        var deleted = Ok.BulkWrite(await _articles.BulkDeleteAsync(Filter.Eq("category", BulkTempCategory)), "bulkDelete");
        var ms = Stats.Ms(t0);
        Ok.Check(deleted.Affected == count, $"bulkDelete affected {deleted.Affected}, expected {count}");
        var left = Ok.Count(await _articles.CountAsync(Filter.Eq("category", BulkTempCategory)), "count bulk deleted");
        Ok.Check(left == 0, $"bulkDelete left {left} docs");
        return Stats.Latency(
            "doc_api",
            "bulk_delete",
            [ms],
            ms,
            count,
            "docs",
            new Dictionary<string, JsonNode?> { ["matched"] = deleted.Matched, ["affected"] = deleted.Affected });
    }

    private async Task<FeatureBenchRow> CollectionExportAsync()
    {
        var limit = env.W("docs", "exportLimit");
        const int runs = 3;
        var samples = new List<double>(runs);
        long totalBytes = 0;
        long totalLines = 0;
        double downloadMs = 0;
        for (var r = 0; r < runs; r++)
        {
            var t0 = Stopwatch.GetTimestamp();
            await using var export = Ok.Export(
                await _articles.ExportStreamAsync(new CollectionExportOptions
                {
                    Format = CollectionExportFormat.Ndjson,
                    Where = Filter.Eq("category", "bulk"),
                    Limit = limit,
                }),
                $"export {r}");
            var bytes = await export.ReadAllBytesAsync();
            var ms = Stats.Ms(t0);
            samples.Add(ms);
            downloadMs += ms;
            var lines = CountLines(bytes);
            Ok.Check(lines > 0, "export returned empty ndjson");
            totalLines += lines;
            totalBytes += bytes.Length;
        }
        return Stats.Latency(
            "doc_api",
            "collection_export",
            samples,
            downloadMs,
            totalLines,
            "docs",
            new Dictionary<string, JsonNode?> { ["runs"] = runs, ["bytes"] = totalBytes },
            totalBytes);
    }

    private static int CountLines(byte[] bytes)
    {
        var lines = 0;
        var content = false;
        foreach (var b in bytes)
        {
            if (b == (byte)'\n')
            {
                lines += content ? 1 : 0;
                content = false;
            }
            else if (b is not ((byte)' ' or (byte)'\r' or (byte)'\t'))
            {
                content = true;
            }
        }
        return lines + (content ? 1 : 0);
    }

    private async Task<FeatureBenchRow> SchemaEvolveAsync()
    {
        var docsCount = env.W("docs", "bulkBatchSize");
        var queries = Math.Max(1, env.W("docs", "queryCount") / 4);
        var name = $"evolve_{env.Slug}_{env.RunTag}";
        var evolve = _db.Collection<EvolveItem>(name);
        Ok.CollectionOrExists(await evolve.CreateCollectionAsync(Fixtures.EvolveItemsSchema()), $"create {name}");
        var seed = new EvolveItem[docsCount];
        for (var i = 0; i < docsCount; i++)
        {
            seed[i] = new EvolveItem($"item-{i}", i);
        }
        Ok.BulkInsertTyped(await evolve.BulkInsertAsync(seed), "seed evolve");
        var started = Stopwatch.GetTimestamp();
        var tf = Stopwatch.GetTimestamp();
        var withField = Ok.AddField(
            await _db.AddFieldAsync(name, CollectionSchemaBuilder.DefineField("priority", FieldType.Whole)),
            "add field priority");
        var addFieldMs = Stats.Ms(tf);
        var ti = Stopwatch.GetTimestamp();
        var withIndex = Ok.CreateIndex(await _db.CreateIndexAsync(name, "by_priority", ["priority", "seq"]), "create index by_priority");
        var createIndexMs = Stats.Ms(ti);
        Ok.Check(withField.Fields.Any(static f => f.Name == "priority"), "priority field missing after addField");
        Ok.Check(withIndex.Indexes.Any(static ix => ix.Name == "by_priority"), "by_priority index missing after createIndex");
        var half = docsCount / 2;
        var tagged = Ok.BulkWrite(await evolve.BulkUpdateAsync(Filter.Lt("seq", half), new JsonObject { ["priority"] = 1 }), "evolve tag priority");
        Ok.Check(tagged.Affected == half, $"evolve tagged {tagged.Affected}, expected {half}");
        var querySamples = new List<double>(queries);
        for (var q = 0; q < queries; q++)
        {
            var t0 = Stopwatch.GetTimestamp();
            var page = Ok.Page(
                await evolve.Query().WhereEq("priority", 1).SortByDesc("seq").Limit(Math.Max(1, half)).RunAsync(),
                $"evolve query {q}");
            querySamples.Add(Stats.Ms(t0));
            Ok.Check(page.Items.Count == half && page.Items.All(static it => it.Data.Priority == 1), $"evolve query {q} returned {page.Items.Count}");
        }
        var wall = Stats.Ms(started);
        return Stats.Latency(
            "doc_api",
            "schema_evolve",
            [addFieldMs, createIndexMs, .. querySamples],
            wall,
            queries + 2,
            "ops",
            new Dictionary<string, JsonNode?>
            {
                ["docs"] = docsCount,
                ["addFieldMs"] = Stats.Round(addFieldMs),
                ["createIndexMs"] = Stats.Round(createIndexMs),
                ["queryP50Ms"] = Stats.P50(querySamples),
            });
    }

    private async Task<FeatureBenchRow> QueryFilteredSortAsync()
    {
        var count = env.W("docs", "queryCount");
        var limit = env.W("docs", "queryLimit");
        await BenchRunner.WarmAsync(BenchRunner.WarmupRuns, async k =>
            Ok.Page(
                await _articles.Query()
                    .WhereEq("category", $"cat-{k % env.Categories}")
                    .WhereGte("score", k % 50)
                    .Include("author")
                    .SortByDesc("score")
                    .Limit(limit)
                    .RunAsync(),
                $"warm query {k}"));
        var samples = new List<double>(count);
        var totalRows = 0;
        for (var i = 0; i < count; i++)
        {
            var t0 = Stopwatch.GetTimestamp();
            var page = Ok.Page(
                await _articles.Query()
                    .WhereEq("category", $"cat-{i % env.Categories}")
                    .WhereGte("score", i % 50)
                    .Include("author")
                    .SortByDesc("score")
                    .Limit(limit)
                    .RunAsync(),
                $"query {i}");
            samples.Add(Stats.Ms(t0));
            totalRows += page.Items.Count;
        }
        Ok.Check(totalRows > 0, "filtered queries returned no rows");
        return Stats.Latency(
            "query_search",
            "query_filtered_sort",
            samples,
            samples.Sum(),
            count,
            "queries",
            new Dictionary<string, JsonNode?> { ["rows"] = totalRows });
    }

    private async Task<FeatureBenchRow> QueryComplexFiltersAsync()
    {
        var count = env.W("docs", "complexFilterCount");
        var limit = env.W("docs", "queryLimit");
        string[] terms = ["SQLITE", "Causal", "ZSTD", "Bm25", "TRANSACTIONS", "webhook"];
        Task<QueryTypedDocumentsOutcome<Article>> RunQuery(int i, out string term, out string c0, out string c1, out string c2, out string c3)
        {
            term = terms[i % terms.Length];
            c0 = $"cat-{i % env.Categories}";
            c1 = $"cat-{(i + 1) % env.Categories}";
            c2 = $"cat-{(i + 2) % env.Categories}";
            c3 = $"cat-{(i + 3) % env.Categories}";
            return _articles.Query()
                .WhereIn("category", c0, c1, c2, c3)
                .WhereIContains("title", term)
                .Where(Filter.Or(Filter.Gte("score", 500), Filter.Lt("views", 25)))
                .Not(Filter.Eq("published", false))
                .SortByDesc("score")
                .Limit(limit)
                .IncludeTotal(false)
                .RunAsync();
        }
        await BenchRunner.WarmAsync(BenchRunner.WarmupRuns, async k =>
            Ok.Page(await RunQuery(k, out _, out _, out _, out _, out _), $"warm complex {k}"));
        var samples = new List<double>(count);
        var totalRows = 0;
        for (var i = 0; i < count; i++)
        {
            var t0 = Stopwatch.GetTimestamp();
            var page = Ok.Page(await RunQuery(i, out var term, out var c0, out var c1, out var c2, out var c3), $"complex query {i}");
            samples.Add(Stats.Ms(t0));
            foreach (var item in page.Items)
            {
                var d = item.Data;
                var ok = (d.Category == c0 || d.Category == c1 || d.Category == c2 || d.Category == c3)
                    && d.Title.Contains(term, StringComparison.OrdinalIgnoreCase)
                    && (d.Score >= 500 || d.Views < 25)
                    && d.Published;
                Ok.Check(ok, $"complex filter {i} returned non-matching doc {item.Id}");
            }
            totalRows += page.Items.Count;
        }
        Ok.Check(totalRows > 0, "complex filters returned 0 rows overall");
        return Stats.Latency(
            "query_search",
            "query_complex_filters",
            samples,
            samples.Sum(),
            count,
            "queries",
            new Dictionary<string, JsonNode?> { ["hits"] = totalRows });
    }

    private async Task<FeatureBenchRow> QueryCursorStreamAsync()
    {
        var expected = env.W("docs", "bulkBatches") * env.W("docs", "bulkBatchSize");
        var limit = env.W("docs", "cursorPageSize");
        var samples = new List<double>();
        var seen = 0;
        var pages = 0;
        var started = Stopwatch.GetTimestamp();
        var t0 = Stopwatch.GetTimestamp();
        await foreach (var outcome in _articles.Query().WhereEq("category", "bulk").Limit(limit).IncludeTotal(false).StreamPagesAsync())
        {
            samples.Add(Stats.Ms(t0));
            seen += Ok.Page(outcome, $"cursor page {pages}").Items.Count;
            pages++;
            t0 = Stopwatch.GetTimestamp();
        }
        Ok.Check(seen == expected, $"cursor stream saw {seen}, expected {expected}");
        return Stats.Latency(
            "query_search",
            "query_cursor_stream",
            samples,
            Stats.Ms(started),
            seen,
            "docs",
            new Dictionary<string, JsonNode?> { ["pages"] = pages, ["limit"] = limit });
    }

    private async Task<FeatureBenchRow> SearchBm25Async()
    {
        string[] terms = ["distributed sqlite", "causal consistency", "zstd cold tiering", "bm25 search indexing", "atomic transactions"];
        var count = env.W("docs", "searchCount");
        await BenchRunner.WarmAsync(BenchRunner.WarmupRuns, async k =>
            Ok.Search(await _articles.Search(terms[k % terms.Length]).WhereEq("published", true).Limit(15).RunAsync(), $"warm search {k}"));
        var samples = new List<double>(count);
        var hits = 0;
        for (var i = 0; i < count; i++)
        {
            var term = terms[i % terms.Length];
            var t0 = Stopwatch.GetTimestamp();
            var res = Ok.Search(await _articles.Search(term).WhereEq("published", true).Limit(15).RunAsync(), $"search {i}");
            samples.Add(Stats.Ms(t0));
            hits += res.Items.Count;
            Ok.Check(res.Items.Count > 0, $"search '{term}' returned 0 hits");
        }
        return Stats.Latency(
            "query_search",
            "search_bm25",
            samples,
            samples.Sum(),
            count,
            "searches",
            new Dictionary<string, JsonNode?> { ["hits"] = hits });
    }

    private async Task<FeatureBenchRow> AggregateGroupByAsync()
    {
        var count = env.W("docs", "aggregateCount");
        await BenchRunner.WarmAsync(BenchRunner.WarmupRuns, async k =>
            Ok.Aggregate(
                await _articles.Aggregate()
                    .Where("published", true)
                    .GroupBy("category")
                    .Count("docs")
                    .Sum("views", "total_views")
                    .Avg("score", "avg_score")
                    .Max("score", "max_score")
                    .RunAsync(),
                $"warm aggregate {k}"));
        var samples = new List<double>(count);
        var groups = 0;
        for (var i = 0; i < count; i++)
        {
            var t0 = Stopwatch.GetTimestamp();
            var agg = Ok.Aggregate(
                await _articles.Aggregate()
                    .Where("published", true)
                    .GroupBy("category")
                    .Count("docs")
                    .Sum("views", "total_views")
                    .Avg("score", "avg_score")
                    .Max("score", "max_score")
                    .RunAsync(),
                $"aggregate {i}");
            samples.Add(Stats.Ms(t0));
            groups = agg.Rows.Count;
            Ok.Check(groups > 0, "aggregate returned 0 groups");
        }
        return Stats.Latency(
            "query_search",
            "aggregate_groupby",
            samples,
            samples.Sum(),
            count,
            "aggs",
            new Dictionary<string, JsonNode?> { ["groups"] = groups });
    }

    private async Task<FeatureBenchRow> TxMultiCollectionAsync()
    {
        RequireIds(1, "tx_multi_collection");
        var count = env.W("docs", "txCount");
        var totalTx = count + BenchRunner.WarmupRuns;
        var scratchDocs = new ScratchDoc[totalTx];
        for (var i = 0; i < totalTx; i++)
        {
            scratchDocs[i] = new ScratchDoc(i);
        }
        var seeded = Ok.BulkInsertTyped(await _scratch.BulkInsertAsync(scratchDocs), "seed tx scratch docs");
        Ok.Check(seeded.Items.Count == totalTx, "tx scratch seed count");
        async Task<double> RunTxAsync(int i)
        {
            var targetArticle = _ids[i % _ids.Count];
            var authorId = $"tx_author_{env.Slug}_{env.RunTag}_{i}";
            var author = new Author($"Tx Author {i}", $"tx-{env.Slug}-{env.RunTag}-{i}@example.com", "gru");
            var article = Fixtures.MakeArticle(30_000 + i, authorId, env.Categories, "tx");
            var t0 = Stopwatch.GetTimestamp();
            var tx = Ok.Transaction(
                await _db.Transaction()
                    .Upsert("authors", authorId, author)
                    .Create("articles", article)
                    .Update("articles", targetArticle, new JsonObject { ["views"] = 9000 + i })
                    .Delete("scratch", seeded.Items[i].Id)
                    .CommitAsync(),
                $"tx {i}");
            var ms = Stats.Ms(t0);
            Ok.Check(tx.Results.Count == 4, $"tx {i} expected 4 results, got {tx.Results.Count}");
            return ms;
        }
        await BenchRunner.WarmAsync(BenchRunner.WarmupRuns, k => RunTxAsync(count + k));
        var samples = new List<double>(count);
        for (var i = 0; i < count; i++)
        {
            samples.Add(await RunTxAsync(i));
        }
        return Stats.Latency(
            "transactions",
            "tx_multi_collection",
            samples,
            samples.Sum(),
            count,
            "txs",
            new Dictionary<string, JsonNode?> { ["opsPerTx"] = 4 });
    }
}
