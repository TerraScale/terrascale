using TerraScale.Ui.Runtime;

namespace TerraScale.Docs.Pages.ViewModels;

internal static class FunctionsSnippets
{
    public const string CliWorkflow = """
        export TS_API_URL="https://terrascale.tech"
        export TS_PROJECT_ID="prj_..."
        export TS_API_KEY="ts_..."

        ts functions init order-worker
        ts functions dev order-worker --port 5081
        ts functions secrets set STRIPE_SECRET --env production < stripe.key
        ts functions deploy order-worker --create --env production
        ts functions logs order-worker --follow
        """;

    public const string CallHandlerExample = """
        export async function createOrder(ctx, args) {
          const apiKey = ctx.secrets.get("BILLING_API_KEY");
          if (!apiKey) throw new ctx.UserError("missing_secret", "Billing key is not set.", 500);

          const order = await ctx.db.transaction("main", async (tx) => {
            const doc = tx.insert("orders", { total: args.total, status: "pending" });
            tx.enqueue("emails", { orderId: doc.id, to: args.email });
            return doc;
          });

          const response = await fetch("https://api.example.com/invoices", {
            method: "POST",
            headers: { authorization: `Bearer ${apiKey}`, "content-type": "application/json" },
            body: JSON.stringify({ orderId: order.id, total: args.total }),
          });
          if (!response.ok) throw new ctx.UserError("billing_failed", "Invoice request failed.", 502);

          const receipt = JSON.stringify(await response.json());
          await ctx.files.put("invoices", `${order.id}.json`, receipt, { contentType: "application/json" });
          const signed = await ctx.files.signedUrl("invoices", `${order.id}.json`, { expiresInSeconds: 300 });
          const audit = await ctx.functions.call("audit-log.record", { orderId: order.id });

          return { orderId: order.id, receiptUrl: signed.url, audit };
        }
        """;

    public const string TriggersExample = """
        import { defineFunction, onQueue, schedule, http } from "@terrascale/functions";

        export default defineFunction({
          databases: ["main"],
          queues: ["main/emails"],
          buckets: ["invoices"],
          secrets: ["BILLING_API_KEY"],
        });

        export const sendEmails = onQueue(
          { queue: "main/emails", batchSize: 5, concurrency: 2 },
          async (ctx, event) => {
            const items = event.messages ?? [event];
            for (const item of items) {
              ctx.log.info("sending", { messageId: item.messageId, attempt: item.attempt });
            }
          },
        );

        export const nightlySummary = schedule(
          "0 6 * * *",
          { timezone: "America/Sao_Paulo", overlap: "skip", catchUp: "none" },
          async (ctx, event) => {
            ctx.log.info("nightly summary", { fireId: event.fireId, scheduledAt: event.scheduledAt });
          },
        );

        export const health = http(
          { path: "/status", methods: ["GET"], access: "public" },
          async (_ctx, _req) => new Response(JSON.stringify({ ok: true }), {
            status: 200,
            headers: { "content-type": "application/json" },
          }),
        );
        """;

    public const string ManifestExample = """
        {
          "formatVersion": 1,
          "language": "javascript",
          "handlers": [
            { "name": "createOrder", "trigger": "call", "access": "api-key" },
            { "name": "sendEmails", "trigger": "queue", "queue": "main/emails", "batchSize": 5, "concurrency": 2 },
            { "name": "nightlySummary", "trigger": "schedule", "cron": "0 6 * * *", "timezone": "America/Sao_Paulo", "overlap": "skip", "catchUp": "none" },
            { "name": "health", "trigger": "http", "path": "/status", "methods": ["GET"], "access": "public" }
          ],
          "databases": ["main"],
          "queues": ["main/emails"],
          "buckets": ["invoices"],
          "secrets": ["BILLING_API_KEY"]
        }
        """;

    public static readonly IReadOnlyList<DocsCodeTab> CallFromSdk =
    [
        new("TypeScript", "TypeScript", """
            import { createClient } from "terrascale";

            const client = createClient({
              url: process.env.TS_URL!,
              apiKey: process.env.TS_KEY!,
            });

            const result = await client.functions().call<{ orderId: string }>(
              "order-worker",
              "createOrder",
              { total: 4200, email: "ada@example.com" },
              { environment: "production", idempotencyKey: "order-42" },
            );
            if (!result.ok) throw result.error;
            console.log(result.data.orderId);
            """),
        new(".NET", "C#", """
            using System.Text.Json;
            using TerraScale;

            using var client = new TerraScaleClient(new TerraScaleClientOptions
            {
                BaseUrl = new Uri(Environment.GetEnvironmentVariable("TS_URL")!),
                ApiKey = Environment.GetEnvironmentVariable("TS_KEY")!,
            });

            var args = JsonSerializer.SerializeToElement(new { total = 4200, email = "ada@example.com" });
            var outcome = await client.Functions.CallAsync(
                projectId,
                "order-worker",
                "createOrder",
                args,
                environment: "production",
                idempotencyKey: "order-42");

            switch (outcome)
            {
                case FunctionCallResult ok:
                    Console.WriteLine(ok.Value.GetRawText());
                    break;
                case ApiFailure error:
                    Console.Error.WriteLine($"{error.StatusCode} {error.Code}: {error.Message}");
                    break;
            }
            """),
        new("Go", "Go", """
            client, err := terrascale.NewClient(terrascale.ClientOptions{
                URL:    os.Getenv("TS_URL"),
                APIKey: os.Getenv("TS_KEY"),
            })
            if err != nil {
                return err
            }

            raw, err := client.Functions().Call(
                ctx,
                projectID,
                "order-worker",
                "createOrder",
                map[string]any{"total": 4200, "email": "ada@example.com"},
                &terrascale.CallFunctionOptions{
                    Environment:    "production",
                    IdempotencyKey: "order-42",
                },
            )
            if err != nil {
                return err
            }
            fmt.Println(string(raw))
            """),
        new("Rust", "Rust", """
            use serde_json::{json, Value};
            use terrascale_sdk::{ClientOptions, TerraScaleClient};

            let client = TerraScaleClient::new(
                ClientOptions::new(std::env::var("TS_URL")?)
                    .api_key(std::env::var("TS_KEY")?),
            )?;

            let out: Value = client
                .functions(Some(&project_id))
                .call(
                    "order-worker",
                    "createOrder",
                    &json!({ "total": 4200, "email": "ada@example.com" }),
                    Some("production"),
                    Some("order-42"),
                    None,
                )
                .await?;
            println!("{out}");
            """),
        new("Python", "Python", """
            import os
            from terrascale import TerraScaleClient

            with TerraScaleClient(
                os.environ["TS_URL"],
                api_key=os.environ["TS_KEY"],
            ) as client:
                out = client.call_function(
                    "order-worker",
                    "createOrder",
                    {"total": 4200, "email": "ada@example.com"},
                    environment="production",
                    idempotency_key="order-42",
                )
                print(out)
            """),
        new("Kotlin", "Kotlin", """
            import kotlinx.serialization.json.buildJsonObject
            import kotlinx.serialization.json.put
            import tech.terrascale.sdk.TerraScaleClient

            val client = TerraScaleClient(
                url = "https://terrascale.tech",
                tokenProvider = { fetchSessionTokenFromYourBackend() },
            )
            val out = client.callFunction(
                function = "order-worker",
                handler = "createOrder",
                args = buildJsonObject {
                    put("total", 4200)
                    put("email", "ada@example.com")
                },
                projectId = projectId,
                environment = "production",
                idempotencyKey = "order-42",
            )
            println(out)
            """),
        new("Dart", "Dart", """
            import 'package:terrascale/terrascale.dart';

            final client = TerraScaleClient(
              url: 'https://terrascale.tech',
              getToken: (_) => fetchSessionTokenFromYourBackend(),
            );
            final out = await client.callFunction(
              'order-worker',
              'createOrder',
              args: {'total': 4200, 'email': 'ada@example.com'},
              projectId: projectId,
              environment: 'production',
              idempotencyKey: 'order-42',
            );
            print(out);
            """),
        new("Swift", "Swift", """
            import TerraScale

            let client = try TerraScaleClient(
                url: "https://terrascale.tech",
                tokenProvider: { _ in try await fetchSessionTokenFromYourBackend() }
            )
            let out = try await client.callFunction(
                function: "order-worker",
                handler: "createOrder",
                args: .object(["total": .number(4200), "email": .string("ada@example.com")]),
                projectId: projectId,
                environment: "production",
                idempotencyKey: "order-42"
            )
            print(out)
            """),
        new("Blood", "Blood", """
            let body = terrascale.call_function(
                .Some(project_id),
                "order-worker",
                "createOrder",
                "{\"total\":4200,\"email\":\"ada@example.com\"}",
                "production",
            )?
            """),
    ];

    public const string CurlCall = """
        curl -X POST "https://terrascale.tech/projects/$TS_PROJECT_ID/functions/order-worker/handlers/createOrder/call?environment=production" \
          -H "Authorization: Bearer $TS_KEY" \
          -H "Content-Type: application/json" \
          -H "Idempotency-Key: order-42" \
          -d '{"total":4200,"email":"ada@example.com"}'
        """;

    public const string CurlHttp = """
        curl -i "https://terrascale.tech/fn/$TS_PROJECT_ID/order-worker/status"
        """;
}
