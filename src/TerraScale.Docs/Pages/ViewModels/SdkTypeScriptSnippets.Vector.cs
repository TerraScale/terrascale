namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class SdkTypeScriptSnippets
{
    public const string VectorSearch = """
        const hits = unwrap(
          await postsCol.vectorSearch('embedding', [0.12, -0.04, 0.33], {
            where: { published: true },
            limit: 5
          })
        )

        for (const hit of hits.items) {
          console.log(hit.id, hit.score)
        }
        """;
}
