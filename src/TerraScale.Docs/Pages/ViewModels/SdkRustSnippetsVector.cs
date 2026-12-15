namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class SdkRustSnippets
{
    public const string VectorSearch = """
        let options = VectorSearchOptions {
            filter: Some(Filter::eq("published", true)),
            limit: Some(5),
            ..VectorSearchOptions::default()
        };
        let hits = posts.vector_search("embedding", &[0.12, -0.04, 0.33], Some(&options)).await?;
        for hit in &hits.items {
            println!("{} {:.3}", hit.id, hit.score);
        }
        """;
}
