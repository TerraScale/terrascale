namespace TerraScale.Dashboard.Pages.Queues.Models;

public static class QueueSnippets
{
    public static IReadOnlyList<DocsCodeTab> Tabs(Uri baseUri, string projectId, string database, string queue)
    {
        ArgumentNullException.ThrowIfNull(baseUri);
        var origin = baseUri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
        var db = database.Length > 0 ? database : "main";
        var q = queue.Length > 0 ? queue : "emails";
        var url = $"{origin}/projects/{projectId}/databases/{db}/queues/{q}";
        return
        [
            new(".NET", "csharp", Dotnet(origin, db, q)),
            new("TypeScript", "typescript", TypeScript(origin, db, q)),
            new("Go", "go", Go(origin, db, q)),
            new("Rust", "rust", Rust(origin, db, q)),
            new("curl", "bash", Curl(url)),
        ];
    }

    private static string Dotnet(string origin, string database, string queue) => $$"""
        using System.Text.Json;
        using TerraScale;

        using var client = new TerraScaleClient(new Uri("{{origin}}"), "YOUR_API_KEY");
        var queue = client.Database("{{database}}").Queue("{{queue}}");

        var body = JsonSerializer.SerializeToElement(new { to = "ada@example.com", template = "welcome" });
        var sent = await queue.SendAsync(body, new QueueSendOptions(DeduplicationId: "welcome:ada"));

        var options = new QueueReceiveOptions(Limit: 10, Wait: TimeSpan.FromSeconds(20));
        if (await queue.ReceiveAsync(options) is QueueReceived batch)
        {
            foreach (var message in batch.Messages)
            {
                await queue.AckAsync(message);
            }
        }
        """;

    private static string TypeScript(string origin, string database, string queue) => $$"""
        import { TerraScaleClient } from "terrascale";

        const client = new TerraScaleClient({ baseUrl: "{{origin}}", apiKey: "YOUR_API_KEY" });
        const queue = client.db("{{database}}").queue("{{queue}}");

        await queue.send({ to: "ada@example.com", template: "welcome" }, { deduplicationId: "welcome:ada" });

        const batch = await queue.receive({ limit: 10, waitMs: 20_000 });
        if (batch.ok) {
          for (const message of batch.data) {
            await queue.ack(message);
          }
        }
        """;

    private static string Go(string origin, string database, string queue) => $$"""
        client := terrascale.New("{{origin}}", terrascale.WithAPIKey("YOUR_API_KEY"))
        q := client.Database("{{database}}").Queue("{{queue}}")

        _, err := q.Send(ctx, map[string]any{"to": "ada@example.com", "template": "welcome"}, &terrascale.QueueSendOptions{
            DeduplicationID: "welcome:ada",
        })

        msgs, err := q.Receive(ctx, &terrascale.QueueReceiveOptions{Limit: 10, WaitMs: 20000})
        for _, m := range msgs {
            _ = q.Ack(ctx, m.ID, m.Lease)
        }
        """;

    private static string Rust(string origin, string database, string queue) => $$"""
        use terrascale_sdk::{QueueReceiveOptions, QueueSendOptions, TerraScaleClient};

        let client = TerraScaleClient::new("{{origin}}")?.api_key("YOUR_API_KEY");
        let queue = client.database("{{database}}").queue("{{queue}}");

        let body = serde_json::json!({ "to": "ada@example.com", "template": "welcome" });
        queue.send(&body, Some(&QueueSendOptions::new().deduplication_id("welcome:ada"))).await?;

        for msg in queue.receive(Some(&QueueReceiveOptions::new().limit(10).wait_ms(20_000))).await? {
            queue.ack(&msg.id, &msg.lease).await?;
        }
        """;

    private static string Curl(string url) => $$"""
        curl -sS -X POST "{{url}}/send" \
          -H "Authorization: Bearer YOUR_API_KEY" \
          -H "Content-Type: application/json" \
          -d '{"body":{"to":"ada@example.com","template":"welcome"},"deduplicationId":"welcome:ada"}'

        curl -sS -X POST "{{url}}/receive" \
          -H "Authorization: Bearer YOUR_API_KEY" \
          -H "Content-Type: application/json" \
          -d '{"limit":10,"waitMs":20000}'
        """;
}
