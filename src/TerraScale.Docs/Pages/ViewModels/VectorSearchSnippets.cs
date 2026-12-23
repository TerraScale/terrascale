using TerraScale.Ui.Runtime;

namespace TerraScale.Docs.Pages.ViewModels;

internal static class VectorSearchSnippets
{
    public const string Python = """
        import os

        from terrascale import TerraScaleClient

        with TerraScaleClient("https://terrascale.tech", api_key=os.environ["TS_KEY"]) as client:
            posts = client.db("main").collection("posts")
            hits = posts.vector_search("embedding", [0.12, -0.04, 0.33], where={"published": True}, limit=5)
            for hit in hits.items:
                print(hit.id, hit.score)
        """;

    public const string PythonAsync = """
        import os

        from terrascale import AsyncTerraScaleClient

        async def similar_posts() -> None:
            async with AsyncTerraScaleClient("https://terrascale.tech", api_key=os.environ["TS_KEY"]) as client:
                posts = client.db("main").collection("posts")
                hits = await posts.vector_search("embedding", [0.12, -0.04, 0.33], where={"published": True}, limit=5)
                for hit in hits.items:
                    print(hit.id, hit.score)
        """;

    public const string Kotlin = """
        import tech.terrascale.sdk.Filter
        import tech.terrascale.sdk.TerraScaleClient
        import tech.terrascale.sdk.VectorSearchOptions

        suspend fun similarPosts(apiKey: String) {
            TerraScaleClient(url = "https://terrascale.tech", token = apiKey).use { client ->
                val hits = client.db("main").collection("posts").vectorSearch(
                    field = "embedding",
                    vector = listOf(0.12, -0.04, 0.33),
                    options = VectorSearchOptions(where = Filter.eq("published", true), limit = 5),
                )
                hits.items.forEach { hit -> println("${hit.id} ${hit.score}") }
            }
        }
        """;

    public const string Swift = """
        import TerraScale

        func similarPosts(apiKey: String) async throws {
            let client = try TerraScaleClient(url: "https://terrascale.tech", token: apiKey)
            let hits = try await client.db("main").collection("posts").vectorSearch(
                field: "embedding",
                vector: [0.12, -0.04, 0.33],
                options: VectorSearchOptions(where: Filter.eq("published", true), limit: 5)
            )
            for hit in hits.items {
                print(hit.id, hit.score)
            }
        }
        """;

    public const string Dart = """
        import 'package:terrascale/terrascale.dart';

        Future<void> similarPosts(String apiKey) async {
          final client = TerraScaleClient(url: 'https://terrascale.tech', token: apiKey);
          try {
            final hits = await client.db('main').collection('posts').vectorSearch(
              'embedding',
              [0.12, -0.04, 0.33],
              options: VectorSearchOptions(where: Filter.eq('published', true), limit: 5),
            );
            for (final hit in hits.items) {
              print('${hit.id} ${hit.score}');
            }
          } finally {
            client.close();
          }
        }
        """;

    public const string Blood = """
        fn similar_posts() needs { terrascale.Api, std.sys.Stdio } fails { terrascale.Error } {
            let posts: terrascale.Collection<Post> = terrascale.db("main").collection("posts")
            let published = terrascale.Filter.eq("published", true)
            let hits = posts.vector_search("embedding", [0.12, -0.04, 0.33], 5, .Some(published))?
            for hit in hits { std.sys.Stdio.eprintln("${hit.id} ${hit.score}") }
        }
        """;

    public static readonly DocsCodeTab[] Tabs =
    [
        new("TypeScript", "TypeScript", SdkTypeScriptSnippets.VectorSearch),
        new(".NET", "C#", SdkDotnetSnippets.VectorSearch),
        new("Go", "Go", SdkGoSnippets.VectorSearch),
        new("Rust", "Rust", SdkRustSnippets.VectorSearch),
        new("Python", "Python", Python),
        new("Python async", "Python", PythonAsync),
        new("Kotlin", "Kotlin", Kotlin),
        new("Swift", "Swift", Swift),
        new("Dart", "Dart", Dart),
        new("Blood", "Blood", Blood),
    ];
}
