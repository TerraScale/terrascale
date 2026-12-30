namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class SdkDotnetSnippets
{
    public const string ShortRoutes = """
        using var client = new TerraScaleClient(
            new Uri("https://terrascale.tech"),
            Environment.GetEnvironmentVariable("TS_KEY"));

        var dbs = await client.Databases.ListAsync();
        var db = client.Database("main");
        var files = client.Files();
        var webhooks = client.Webhooks();
        """;

    public const string OutcomeHelpers = """
        var outcome = await posts.GetAsync(postId);

        if (outcome.TryGet(out var doc, out var failure))
        {
            Console.WriteLine(doc.Data.Title);
        }
        else
        {
            Console.WriteLine($"{failure.Code}: {failure.Message}");
        }

        var label = outcome.Match(
            found => found.Data.Title,
            err => $"error ({err.Code})");
        """;

    public const string ListCountGet = """
        var listed = await posts.ListAsync(new ListDocumentsOptions
        {
            Where = Filter.And(Filter.Eq("published", true), Filter.Gte("views", 10)),
            Sort = [new SortSpec("views", SortDirection.Desc), new SortSpec("title")],
            Select = ["title", "views"],
            Limit = 20,
        });

        var total = await posts.CountAsync(Filter.Eq("published", true));

        var single = await posts.GetAsync("welcome", new GetDocumentOptions
        {
            Include = ["author"],
            Select = ["title", "views"],
        });

        var first = await posts.Query()
            .Where("published", true)
            .SortByDesc("views")
            .FirstAsync();

        var found = await posts.Search("hybrid documents")
            .Where("published", true)
            .Include("author")
            .Limit(20)
            .RunAsync();

        var ranked = await posts.Search("hybrid documents")
            .Match(SearchMatch.Any)
            .Languages(SearchLanguage.En, SearchLanguage.Pt)
            .Limit(1000)
            .RunIdsAsync();
        """;

    public const string LiveQueries = """
        await using var live = db.Live(new LiveSessionOptions
        {
            Debounce = TimeSpan.FromMilliseconds(16),
            IdleTimeout = TimeSpan.FromSeconds(60),
        });

        using var feed = live.Query<Post>(
            "posts",
            q => q.Where("published", true).Include("author").SortByDesc("views").Limit(50));

        feed.Changed += () => Console.WriteLine($"{feed.Current.Items.Count} rows ({feed.Current.Status})");

        Console.WriteLine(DescribeMutation(await feed.InsertAsync(new Post("Live post", authorId, Published: true))));
        Console.WriteLine(DescribeMutation(await feed.UpdateAsync("welcome", new JsonObject { ["views"] = 99 })));
        Console.WriteLine(DescribeMutation(await feed.DeleteAsync("draft-1")));

        await foreach (var change in feed.ChangesAsync(cancellationToken))
        {
            Console.WriteLine(DescribeChange(change));
        }

        static string DescribeChange(LiveChange<Post> change) => change switch
        {
            LiveReset<Post> reset => $"reset: {reset.Result.Items.Count} rows",
            LiveDelta<Post> delta => $"delta: {delta.Ops.Count} ops, total {delta.Total}",
            LiveFailed failed => $"live error {failed.Error.Code}: {failed.Error.Message}",
        };

        static string DescribeMutation(LiveMutationOutcome outcome) => outcome switch
        {
            MutationSettled settled => $"settled {settled.Id}",
            MutationRejected rejected => $"rejected {rejected.Id}: {rejected.Failure.Code}",
            MutationOutcomeUnknown unknown => $"check the saved document before retrying {unknown.Id}",
            MutationTimedOut timedOut => $"timed out {timedOut.Id}",
        };
        """;

    public const string WatchQueries = """
        await foreach (var snapshot in posts.Query()
            .WhereEq("published", true)
            .SortByDesc("views")
            .Limit(20)
            .WatchAsync(cancellationToken))
        {
            Console.WriteLine(DescribeSnapshot(snapshot));
        }

        await foreach (var snapshot in db.Collection("events").Query()
            .WhereEq("level", "error")
            .IncludeTotal()
            .WatchAsync(new LiveSessionOptions { Debounce = TimeSpan.Zero }, cancellationToken))
        {
            Console.WriteLine($"{snapshot.Status}: {snapshot.Items.Count} of {snapshot.Total} events");
        }

        await using var live = db.Live();
        using var top = live.Watch(posts.Query().WhereEq("published", true).SortByDesc("views").Limit(10));
        using var drafts = live.Watch(posts.Query().WhereEq("published", false).Limit(10), name: "drafts");

        await foreach (var snapshot in top.SnapshotsAsync(cancellationToken))
        {
            Console.WriteLine($"{DescribeSnapshot(snapshot)} | drafts: {drafts.Current.Items.Count}");
        }

        static string DescribeSnapshot(LiveResult<Post> snapshot) => snapshot.Error is { } error
            ? $"{snapshot.Status}: {error.Code} {error.Message}"
            : $"{snapshot.Status}: {string.Join(", ", snapshot.Items.Select(item => item.Data.Title))}";
        """;
}
