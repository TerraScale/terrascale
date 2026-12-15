namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class SdkDotnetSnippets
{
    public const string VectorSearch = """
        var hits = await posts.VectorSearchAsync(
            "embedding",
            [0.12f, -0.04f, 0.33f],
            where: Filter.Eq("published", true),
            limit: 5);

        Console.WriteLine(hits switch
        {
            VectorSearchResponse response => string.Join(", ", response.Items.Select(hit => $"{hit.Id} {hit.Score:F3}")),
            ApiFailure failure => $"{failure.StatusCode} {failure.Code}: {failure.Message}",
        });
        """;
}
