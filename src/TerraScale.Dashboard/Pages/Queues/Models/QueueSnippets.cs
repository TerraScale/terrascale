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
        if (await queue.ReceiveAsync(options) is QueueReceiveResponse batch)
        {
            foreach (var message in batch.Messages)
            {
                await queue.AckAsync(message);
            }
        }
        """;

    private static string TypeScript(string origin, string database, string queue) => $$"""
        import { createClient } from "terrascale";

        const client = createClient({ url: "{{origin}}", apiKey: "YOUR_API_KEY" });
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
        client, err := terrascale.NewClient(terrascale.ClientOptions{
            URL:    "{{origin}}",
            APIKey: "YOUR_API_KEY",
        })
        if err != nil {
            return err
        }
        q := client.DB("{{database}}").Queue("{{queue}}")

        _, err = q.Send(ctx, map[string]any{"to": "ada@example.com", "template": "welcome"}, &terrascale.SendOptions{
            DeduplicationID: "welcome:ada",
        })

        limit := 10
        msgs, err := q.Receive(ctx, &terrascale.ReceiveOptions{Limit: &limit, Wait: 20 * time.Second})
        for _, m := range msgs {
            _, _ = q.Ack(ctx, m.ID, m.Lease)
        }
        """;

    private static string Rust(string origin, string database, string queue) => $$"""
        use std::time::Duration;
        use terrascale_sdk::{ClientOptions, ReceiveOptions, SendOptions, TerraScaleClient};

        let client = TerraScaleClient::new(ClientOptions::new("{{origin}}").api_key("YOUR_API_KEY"))?;
        let queue = client.db("{{database}}").queue("{{queue}}");

        let body = serde_json::json!({ "to": "ada@example.com", "template": "welcome" });
        queue.send(&body, Some(&SendOptions { deduplication_id: Some("welcome:ada".into()), ..Default::default() }), None).await?;

        let receive = ReceiveOptions { limit: Some(10), wait: Some(Duration::from_secs(20)), ..Default::default() };
        for msg in queue.receive::<serde_json::Value>(&receive, None).await? {
            queue.ack(&msg.id, &msg.lease, None).await?;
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
