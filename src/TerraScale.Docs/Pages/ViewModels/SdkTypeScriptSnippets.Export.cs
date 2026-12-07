namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class SdkTypeScriptSnippets
{
    public const string Export = """
        const posts = db.collection("posts");

        const ndjson = await posts.export({
          format: "ndjson",
          where: { published: true },
          sort: { field: "createdAt", direction: "desc" },
          select: ["title", "views"],
          limit: 20_000,
        });
        if (ndjson.ok) {
          const documents = ndjson.data.split("\n").filter(Boolean).map((line) => JSON.parse(line));
          console.log(documents.length, "exported");
        }

        const json = await posts.export({ format: "json" });
        if (json.ok) {
          console.log(JSON.parse(json.data).length, "exported as one array");
        }

        const imported = await posts.bulkInsert([
          { title: "First", views: 12 },
          { id: "second", title: "Second", views: 7 },
        ]);
        console.log(imported.ok ? imported.data.count : imported.error.message);
        """;
}
