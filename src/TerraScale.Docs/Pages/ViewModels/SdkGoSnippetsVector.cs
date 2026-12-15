namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class SdkGoSnippets
{
    public const string VectorSearch = """
        hits, err := posts.VectorSearch(ctx, "embedding", []float64{0.12, -0.04, 0.33}, &terrascale.VectorSearchOptions{
            Where: terrascale.Ptr(terrascale.Eq("published", true)),
            Limit: terrascale.Int(5),
        })
        if err != nil {
            return err
        }
        for _, hit := range hits.Items {
            fmt.Println(hit.ID, hit.Score)
        }
        """;
}
