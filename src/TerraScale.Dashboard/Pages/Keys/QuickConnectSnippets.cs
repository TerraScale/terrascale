using TerraScale.Dashboard.Pages.Docs;

namespace TerraScale.Dashboard.Pages.Keys;

public static class QuickConnectSnippets
{
    public const string KeyPlaceholder = "YOUR_API_KEY";

    public const string Database = "main";

    public const string Collection = "tasks";

    public static IReadOnlyList<DocsCodeTab> Tabs(Uri publicUri, string projectId, string? apiKey)
    {
        ArgumentNullException.ThrowIfNull(publicUri);
        ArgumentNullException.ThrowIfNull(projectId);
        var url = publicUri.GetLeftPart(UriPartial.Authority);
        var key = apiKey is { Length: > 0 } secret ? secret : KeyPlaceholder;
        return
        [
            new DocsCodeTab(".NET", "csharp", Dotnet(url, projectId, key)),
            new DocsCodeTab("TypeScript", "typescript", TypeScript(url, projectId, key)),
            new DocsCodeTab("curl", "bash", Curl(url, projectId, key)),
        ];
    }

    private static string Dotnet(string url, string projectId, string key) =>
        $$"""
        using TerraScale.Sdk;

        using var client = new TerraScaleClient(new Uri("{{url}}"), "{{key}}");
        var tasks = client.Database("{{projectId}}", "{{Database}}").Collection("{{Collection}}");

        Console.WriteLine(await tasks.ListAsync(new ListDocumentsOptions { Limit = 10 }) switch
        {
            QueryResponse page => $"{page.Total} documents in {{Collection}}",
            ApiFailure failure => $"{failure.Code}: {failure.Message}",
        });

        if (await tasks.ExportStreamAsync() is DownloadedExport export)
        {
            await using (export)
            {
                await foreach (var document in export.ReadDocumentsAsync())
                {
                    Console.WriteLine(document.Id);
                }
            }
        }
        """;

    private static string TypeScript(string url, string projectId, string key) =>
        $$"""
        import { createClient } from "@terrascale/sdk";

        const client = createClient({ url: "{{url}}", apiKey: "{{key}}" });
        const tasks = client.db("{{projectId}}", "{{Database}}").collection("{{Collection}}");

        const page = await tasks.list({ limit: 10 });
        console.log(page.ok ? `${page.data.total} documents` : page.error.message);

        const ndjson = await tasks.export({ format: "ndjson", limit: 1000 });
        if (ndjson.ok) {
          console.log(ndjson.data.split("\n").filter(Boolean).length, "exported");
        }
        """;

    private static string Curl(string url, string projectId, string key) =>
        $$"""
        curl -s "{{url}}/projects/{{projectId}}/databases" \
          -H "Authorization: Bearer {{key}}"

        curl -s "{{url}}/projects/{{projectId}}/databases/{{Database}}/collections/{{Collection}}/documents?limit=10" \
          -H "Authorization: Bearer {{key}}"

        curl -s "{{url}}/projects/{{projectId}}/databases/{{Database}}/collections/{{Collection}}/export?format=ndjson" \
          -H "Authorization: Bearer {{key}}" -o {{Collection}}.ndjson
        """;
}
