using System.Diagnostics;
using System.Text.Json.Nodes;
using TerraScale.Sdk;

namespace TerraScaleBench;

public sealed partial class E2eSuite(BenchEnv env, TerraScaleClient client)
{
    private const string CollectionName = "cs_e2e_items";
    private readonly DatabaseClient _db = client.Database(env.ProjectId, env.Database);
    private readonly List<E2eStep> _steps = [];

    private CollectionClient<Item> Items => _db.Collection<Item>();

    public async Task<IReadOnlyList<E2eStep>> RunAsync()
    {
        await StepAsync("schema: CollectionSchemaBuilder strict schema + indexes via [TerraScaleCollection]", SchemaAsync);
        await StepAsync("crud: insert/get/update+$unset/upsert/delete with typed source-gen codecs", CrudAsync);
        await StepAsync("crud: ExpectedUpdatedAt precondition rejects stale write", PreconditionAsync);
        await StepAsync("transaction: TransactionBuilder create/update/delete commits atomically", TransactionAsync);
        await StepAsync("transaction: failing op rolls back the whole batch", TransactionRollbackAsync);
        await StepAsync("query: fluent WhereEq..WhereIsNotNull match server results", FluentFiltersAsync);
        await StepAsync("query: FirstAsync (includeTotal false) + NoDocumentFound", FirstAsync);
        await StepAsync("query: StreamPagesAsync cursor streaming over 120 docs (limit 25)", StreamPagesAsync);
        await StepAsync("query: CountAsync, Aggregate and BM25 SearchAsync", CountAggregateSearchAsync);
        await StepAsync("query: [TerraScaleDocument] projection type via Select", ProjectionAsync);
        await StepAsync("live: LiveClient receives put/chg/rm frames from a second client", LiveFramesAsync);
        await StepAsync("live: optimistic insert visible before ack, settles without duplicates", OptimisticInsertAsync);
        await StepAsync("live: optimistic update rejected by server constraint rolls back", OptimisticRollbackAsync);
        await StepAsync("realtime: overflow reopens with one ChangeResync; a 401 replays once with a refreshed token", ResyncAndRefreshAsync);
        return _steps;
    }

    private async Task StepAsync(string name, Func<Task<string?>> body)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            var detail = await body();
            _steps.Add(new E2eStep(name, true, Stats.Ms(started), detail));
            Emitter.Log($"  ✓ {name}{(detail is null ? string.Empty : $" ({detail})")}");
        }
        catch (Exception ex) when (ex is SdkCallFailed or InvalidOperationException or TimeoutException or OperationCanceledException)
        {
            _steps.Add(new E2eStep(name, false, Stats.Ms(started), ex.Message));
            Emitter.Log($"  ✗ {name}: {ex.Message}");
        }
    }

    private async Task<string?> SchemaAsync()
    {
        var schema = new CollectionSchemaBuilder()
            .StrictSchema()
            .Text("title", required: true, maxLength: 200, searchable: true)
            .Text("category", required: true)
            .Whole("score", required: true, min: 0)
            .Bool("active")
            .Whole("views", min: 0)
            .Json("tags")
            .Index("by_category", "category")
            .Index("by_score", "score");
        var definition = Ok.Created(await Items.CreateCollectionAsync(schema), "create collection");
        Ok.Check(definition.Name == CollectionName, $"collection name {definition.Name}");
        Ok.Check(definition.Fields.Count >= 6, $"expected 6 fields, got {definition.Fields.Count}");
        return $"{definition.Fields.Count} fields, mode {definition.Mode}";
    }

    private async Task<string?> CrudAsync()
    {
        var created = Ok.Doc(await Items.InsertAsync(new Item("crud doc", "crud", 10, true, 1, ["a", "b"])), "insert");
        var fetched = Ok.Doc(await Items.GetAsync(created.Id), "get");
        Ok.Check(fetched.Data == created.Data with { Tags = fetched.Data.Tags }, "fetched data differs from inserted");
        Ok.Check(fetched.Data.Tags is ["a", "b"], "tags did not round-trip");
        var updated = Ok.Doc(
            await Items.UpdateAsync(created.Id, new JsonObject { ["views"] = 42, ["score"] = 11 }, new UpdateOptions { Unset = ["tags"] }),
            "update");
        Ok.Check(updated.Data.Views == 42 && updated.Data.Score == 11, "partial update not applied");
        Ok.Check(updated.Data.Tags is null, "$unset tags not applied");
        Ok.Check(updated.Data.Title == "crud doc", "partial update clobbered title");
        var upserted = Ok.Doc(await Items.UpsertAsync("crud-upsert", new Item("upserted", "crud", 5)), "upsert");
        Ok.Check(upserted.Id == "crud-upsert", "upsert id mismatch");
        var deleted = Ok.Deleted(await Items.DeleteAsync(created.Id), "delete");
        Ok.Check(deleted.Id == created.Id, "delete id mismatch");
        var gone = Ok.FailureCode(await Items.GetAsync(created.Id));
        Ok.Check(gone == ApiErrorCodes.DocumentNotFound, $"deleted doc still readable ({gone})");
        return $"id {created.Id}";
    }

    private async Task<string?> PreconditionAsync()
    {
        var doc = Ok.Doc(await Items.InsertAsync(new Item("precondition", "crud", 1)), "insert");
        Ok.Doc(await Items.UpdateAsync(doc.Id, new JsonObject { ["views"] = 1 }), "first update");
        var stale = await Items.UpdateAsync(doc.Id, new JsonObject { ["views"] = 2 }, new UpdateOptions { ExpectedUpdatedAt = doc.UpdatedAt });
        var code = Ok.FailureCode(stale);
        Ok.Check(code == ApiErrorCodes.PreconditionFailed, $"stale update returned {code ?? "success"}");
        return code;
    }

    private async Task<string?> TransactionAsync()
    {
        var committed = Ok.Committed(
            await _db.Transaction()
                .Create(CollectionName, new Item("tx one", "tx", 1), id: "tx-1")
                .Create(CollectionName, new Item("tx two", "tx", 2), id: "tx-2")
                .Update(CollectionName, "tx-1", new JsonObject { ["views"] = 77 })
                .Delete(CollectionName, "tx-2")
                .CommitAsync(),
            "commit");
        Ok.Check(committed.Results.Count == 4, $"expected 4 results, got {committed.Results.Count}");
        var one = Ok.Doc(await Items.GetAsync("tx-1"), "get tx-1");
        Ok.Check(one.Data.Views == 77, "transaction update not applied");
        Ok.Check(Ok.FailureCode(await Items.GetAsync("tx-2")) == ApiErrorCodes.DocumentNotFound, "transaction delete not applied");
        return $"{committed.Results.Count} ops";
    }

    private async Task<string?> TransactionRollbackAsync()
    {
        var outcome = await _db.Transaction()
            .Create(CollectionName, new Item("tx rollback", "tx", 3), id: "tx-rollback")
            .Update(CollectionName, "tx-missing-document", new JsonObject { ["views"] = 1 })
            .CommitAsync();
        var code = Ok.FailureCode(outcome);
        Ok.Check(code is not null, "transaction with a missing target unexpectedly committed");
        Ok.Check(Ok.FailureCode(await Items.GetAsync("tx-rollback")) == ApiErrorCodes.DocumentNotFound, "rolled back create is visible");
        return code;
    }

    private async Task<string?> FluentFiltersAsync()
    {
        var seeded = new List<Item>();
        for (var i = 0; i < 40; i++)
        {
            var item = new Item($"filter {i} {(i % 2 == 0 ? "Even" : "odd")}", "filters", i, i % 3 == 0 ? null : i % 2 == 0, i % 4 == 0 ? null : i * 10);
            seeded.Add(item);
            Ok.Doc(await Items.InsertAsync(item), $"seed {i}");
        }
        var cases = new (string Name, Func<DocumentQuery<Item>, DocumentQuery<Item>> Build, Func<Item, bool> Expect)[]
        {
            ("WhereEq", q => q.WhereEq("score", 7), x => x.Score == 7),
            ("WhereNeq", q => q.WhereNeq("score", 7), x => x.Score != 7),
            ("WhereGt", q => q.WhereGt("score", 30), x => x.Score > 30),
            ("WhereGte", q => q.WhereGte("score", 30), x => x.Score >= 30),
            ("WhereLt", q => q.WhereLt("score", 5), x => x.Score < 5),
            ("WhereLte", q => q.WhereLte("score", 5), x => x.Score <= 5),
            ("WhereIn", q => q.WhereIn("score", 1, 2, 3, 39), x => x.Score is 1 or 2 or 3 or 39),
            ("WhereNotIn", q => q.WhereNotIn("score", 1, 2, 3), x => x.Score is not (1 or 2 or 3)),
            ("WhereContains", q => q.WhereContains("title", "Even"), x => x.Title.Contains("Even", StringComparison.Ordinal)),
            ("WhereIContains", q => q.WhereIContains("title", "even"), x => x.Title.Contains("even", StringComparison.OrdinalIgnoreCase)),
            ("WhereStartsWith", q => q.WhereStartsWith("title", "filter 1"), x => x.Title.StartsWith("filter 1", StringComparison.Ordinal)),
            ("WhereIsNull", q => q.WhereIsNull("views"), x => x.Views is null),
            ("WhereIsNotNull", q => q.WhereIsNotNull("active"), x => x.Active is not null),
        };
        foreach (var (name, build, expect) in cases)
        {
            var expected = seeded.Where(expect).Select(x => x.Title).Order(StringComparer.Ordinal).ToList();
            var page = Ok.Page(await build(Items.Query().WhereEq("category", "filters")).Limit(100).RunAsync(), name);
            var actual = page.Items.Select(d => d.Data.Title).Order(StringComparer.Ordinal).ToList();
            Ok.Check(expected.SequenceEqual(actual), $"{name}: expected {expected.Count} rows, got {actual.Count}");
        }
        return $"{cases.Length} operators verified";
    }

    private async Task<string?> FirstAsync()
    {
        var first = await Items.Query().WhereEq("category", "filters").SortByDesc("score").FirstAsync();
        var title = first switch
        {
            TypedDocument<Item> doc => doc.Data.Title,
            NoDocumentFound => throw new InvalidOperationException("FirstAsync found nothing"),
            ApiFailure failure => throw new SdkCallFailed("first", failure),
        };
        Ok.Check(title.StartsWith("filter 39", StringComparison.Ordinal), $"FirstAsync returned {title}");
        var none = await Items.Query().WhereEq("category", "no-such-category").FirstAsync();
        var missing = none switch
        {
            TypedDocument<Item> => false,
            NoDocumentFound => true,
            ApiFailure failure => throw new SdkCallFailed("first none", failure),
        };
        Ok.Check(missing, "FirstAsync on empty filter did not yield NoDocumentFound");
        return title;
    }

    private async Task<string?> StreamPagesAsync()
    {
        var tx = _db.Transaction();
        for (var i = 0; i < 120; i++)
        {
            tx.Create(CollectionName, new Item($"stream {i:D3}", "stream", i));
        }
        Ok.Committed(await tx.CommitAsync(), "seed stream");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var pages = 0;
        var lastScore = -1L;
        await foreach (var outcome in Items.Query().WhereEq("category", "stream").SortBy("score").Limit(25).IncludeTotal(false).StreamPagesAsync())
        {
            var page = Ok.Page(outcome, $"page {pages}");
            pages++;
            foreach (var doc in page.Items)
            {
                Ok.Check(ids.Add(doc.Id), $"duplicate {doc.Id} across pages");
                Ok.Check(doc.Data.Score > lastScore, "cursor pages out of order");
                lastScore = doc.Data.Score;
            }
        }
        Ok.Check(ids.Count == 120, $"streamed {ids.Count} docs, expected 120");
        Ok.Check(pages == 5, $"expected 5 pages, got {pages}");
        return $"{ids.Count} docs in {pages} pages";
    }

    private async Task<string?> CountAggregateSearchAsync()
    {
        var count = Ok.Count(await Items.CountAsync(Filter.Eq("category", "stream")), "count");
        Ok.Check(count == 120, $"count {count}");
        var agg = Ok.Aggregated(await Items.Aggregate().Where("category", "stream").Count("n").Sum("score", "total").RunAsync(), "aggregate");
        var row = agg.Rows.Single();
        Ok.Check(row["n"].GetInt64() == 120 && row["total"].GetDouble() == 7140, $"aggregate n={row["n"]} total={row["total"]}");
        var hits = Ok.Page(await Items.SearchAsync("stream", limit: 10), "search");
        Ok.Check(hits.Items.Count == 10 && hits.Items.All(h => h.Data.Title.StartsWith("stream", StringComparison.Ordinal)), "BM25 search returned unexpected rows");
        return $"count {count}, sum 7140, {hits.Items.Count} search hits";
    }

    private async Task<string?> ProjectionAsync()
    {
        var summaries = _db.Collection<ItemSummary>(CollectionName);
        var page = Ok.Page(await summaries.Query().WhereEq("category", "stream").Select("title", "score").SortByDesc("score").Limit(3).RunAsync(), "projection");
        Ok.Check(page.Items.Count == 3 && page.Items[0].Data is { Title: "stream 119", Score: 119 }, "projection mismatch");
        return page.Items[0].Data.ToString();
    }
}
