using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Databases.Models;

public static class MessagingSnippets
{
    public static IReadOnlyList<DocsCodeTab> QueueTabs(Uri publicUri, string projectId, string database, string queue)
    {
        ArgumentNullException.ThrowIfNull(publicUri);
        var url = publicUri.GetLeftPart(UriPartial.Authority);
        const string key = QuickConnectSnippets.KeyPlaceholder;
        var targetQueue = string.IsNullOrWhiteSpace(queue) ? "emails" : queue;
        return
        [
            new(".NET", "csharp", $$"""
                using System.Text.Json;
                using TerraScale.Sdk;

                using var client = new TerraScaleClient(new Uri("{{url}}"), "{{key}}");
                var queue = client.Database("{{database}}").Queue("{{targetQueue}}");

                var body = JsonSerializer.SerializeToElement(new { to = "ada@example.com", template = "welcome" });
                var sent = await queue.SendAsync(body, new QueueSendOptions(DeduplicationId: "welcome:ada"));

                if (await queue.ReceiveAsync(new QueueReceiveOptions(Limit: 10, Wait: TimeSpan.FromSeconds(20))) is QueueReceiveResponse batch)
                {
                    foreach (var message in batch.Messages)
                    {
                        await queue.AckAsync(message);
                    }
                }
                """),
            new("TypeScript", "typescript", $$"""
                import { createClient } from '@terrascale/sdk'

                const ts = createClient({ url: '{{url}}', apiKey: '{{key}}' })
                const queue = ts.db('{{database}}').queue('{{targetQueue}}')

                const sent = await queue.send({ to: 'ada@example.com', template: 'welcome' }, { deduplicationId: 'welcome:ada' })
                if (!sent.ok) throw sent.error

                const batch = await queue.receive({ limit: 10, waitMs: 20_000 })
                if (batch.ok) {
                  for (const message of batch.data.messages) {
                    await queue.ack(message.id, message.lease)
                  }
                }
                """),
            new("Go", "go", $$"""
                package main

                import (
                    "context"
                    "log"

                    terrascale "github.com/TerraScale/terrascale/sdk/go"
                )

                func main() {
                    client, err := terrascale.NewClient(terrascale.ClientOptions{URL: "{{url}}", APIKey: "{{key}}"})
                    if err != nil {
                        log.Fatal(err)
                    }
                    ctx := context.Background()
                    queue := client.DB("{{database}}").Queue("{{targetQueue}}")
                    if _, err := queue.Send(ctx, map[string]string{"to": "ada@example.com", "template": "welcome"}, nil); err != nil {
                        log.Fatal(err)
                    }
                }
                """),
            new("Rust", "rust", $$"""
                use serde_json::json;
                use terrascale_sdk::{ClientOptions, SdkResult, TerraScaleClient};

                #[tokio::main]
                async fn main() -> SdkResult<()> {
                    let client = TerraScaleClient::new(ClientOptions::new("{{url}}").api_key("{{key}}"))?;
                    let queue = client.db("{{database}}").queue("{{targetQueue}}");
                    queue.send(&json!({ "to": "ada@example.com", "template": "welcome" }), None, None).await?;
                    Ok(())
                }
                """),
            new("curl", "bash", $$"""
                curl -s -X POST "{{url}}/projects/{{projectId}}/databases/{{database}}/queues/{{targetQueue}}/send" \
                  -H "Authorization: Bearer {{key}}" \
                  -H 'Content-Type: application/json' \
                  -d '{"body":{"to":"ada@example.com","template":"welcome"},"deduplicationId":"welcome:ada"}'

                curl -s -X POST "{{url}}/projects/{{projectId}}/databases/{{database}}/queues/{{targetQueue}}/receive" \
                  -H "Authorization: Bearer {{key}}" \
                  -H 'Content-Type: application/json' \
                  -d '{"limit":10,"waitMs":20000}'
                """),
        ];
    }

    public static IReadOnlyList<DocsCodeTab> ChannelTabs(Uri publicUri, string projectId, string database, string channel)
    {
        ArgumentNullException.ThrowIfNull(publicUri);
        var url = publicUri.GetLeftPart(UriPartial.Authority);
        var wsScheme = string.Equals(publicUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ? "ws" : "wss";
        var wsOrigin = $"{wsScheme}://{publicUri.Authority}";
        const string key = QuickConnectSnippets.KeyPlaceholder;
        var targetChannel = string.IsNullOrWhiteSpace(channel) ? "room:lobby" : channel;
        return
        [
            new("WebSocket", "javascript", $$"""
                const socket = new WebSocket("{{wsOrigin}}/projects/{{projectId}}/databases/{{database}}/channels/socket");

                socket.addEventListener("open", () => {
                  socket.send(JSON.stringify({ op: "subscribe", channel: "{{targetChannel}}" }));
                });

                socket.addEventListener("message", ({ data }) => {
                  const frame = JSON.parse(data);
                  if (frame.op === "subscribed") {
                    socket.send(JSON.stringify({ op: "track", channel: "{{targetChannel}}", data: { name: "Ada" } }));
                  }
                  if (frame.op === "broadcast") console.log(frame.event, frame.data);
                  if (frame.op === "presence") console.log("online", frame.data);
                });
                """),
            new(".NET", "csharp", $$"""
                using System.Text.Json;
                using TerraScale.Sdk;

                using var client = new TerraScaleClient(new Uri("{{url}}"), "{{key}}");
                var channel = client.Database("{{database}}").Channel("{{targetChannel}}");

                var payload = JsonSerializer.SerializeToElement(new { message = "Hello from .NET" });
                var status = await channel.BroadcastAsync("update", payload);
                if (status is ApiFailure error)
                {
                    Console.Error.WriteLine(error.Message);
                }
                """),
            new("TypeScript", "typescript", $$"""
                import { createClient } from '@terrascale/sdk'

                const ts = createClient({ url: '{{url}}', apiKey: '{{key}}' })
                const status = await ts.db('{{database}}').channel('{{targetChannel}}').broadcast('update', {
                  message: 'Hello from TypeScript',
                })
                if (!status.ok) throw status.error
                """),
            new("Go", "go", $$"""
                package main

                import (
                    "context"
                    "log"

                    terrascale "github.com/TerraScale/terrascale/sdk/go"
                )

                func main() {
                    client, err := terrascale.NewClient(terrascale.ClientOptions{URL: "{{url}}", APIKey: "{{key}}"})
                    if err != nil {
                        log.Fatal(err)
                    }
                    if err := client.DB("{{database}}").Broadcast(context.Background(), "{{targetChannel}}", "update", map[string]string{
                        "message": "Hello from Go",
                    }); err != nil {
                        log.Fatal(err)
                    }
                }
                """),
            new("Rust", "rust", $$"""
                use serde_json::json;
                use terrascale_sdk::{ClientOptions, SdkResult, TerraScaleClient};

                #[tokio::main]
                async fn main() -> SdkResult<()> {
                    let client = TerraScaleClient::new(ClientOptions::new("{{url}}").api_key("{{key}}"))?;
                    client.db("{{database}}").broadcast("{{targetChannel}}", "update", &json!({ "message": "Hello from Rust" }), None).await?;
                    Ok(())
                }
                """),
            new("curl", "bash", $$"""
                curl -s -X POST "{{url}}/projects/{{projectId}}/databases/{{database}}/channels/{{targetChannel}}/broadcast" \
                  -H "Authorization: Bearer {{key}}" \
                  -H 'Content-Type: application/json' \
                  -d '{"event":"update","data":{"message":"Hello from curl"} }'
                """),
        ];
    }

    public static string SubscribeFrame(string channel) =>
        $$"""{"op":"subscribe","channel":"{{channel}}"}""";
}
