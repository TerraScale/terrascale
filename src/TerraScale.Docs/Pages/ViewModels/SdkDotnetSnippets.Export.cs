namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class SdkDotnetSnippets
{
    public const string Export = """
        var posts = client.Database("main").Collection("posts");

        var exported = await posts.ExportStreamAsync(new CollectionExportOptions
        {
            Format = CollectionExportFormat.Ndjson,
            Where = Filter.Eq("published", true),
            Sort = [new SortSpec("createdAt", SortDirection.Desc)],
            Select = ["title", "views"],
            Limit = 20_000,
        });

        await using (var download = exported switch
        {
            DownloadedExport file => file,
            ApiFailure failure => throw new InvalidOperationException(failure.Message),
        })
        {
            Console.WriteLine($"{download.FileName} ({download.ContentType})");
            await foreach (var document in download.ReadDocumentsAsync())
            {
                Console.WriteLine(document.Id);
            }
        }
        """;

    public const string Import = """
        JsonObject[] rows =
        [
            new() { ["title"] = "First", ["views"] = 12 },
            new() { ["id"] = "second", ["title"] = "Second", ["views"] = 7 },
        ];

        Console.WriteLine(await posts.BulkInsertAsync(rows) switch
        {
            BulkInsertResponse inserted => $"{inserted.Count} documents inserted atomically",
            ApiFailure failure => $"{failure.Code}: {failure.Message}",
        });
        """;
}
