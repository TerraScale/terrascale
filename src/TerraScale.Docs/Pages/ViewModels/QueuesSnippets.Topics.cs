using TerraScale.Ui.Runtime;

namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class QueuesSnippets
{
    public const string TopicHttp = """
        curl -s -X PUT "$TS_URL/databases/main/topics/orders/queues/emails" \
          -H "Authorization: Bearer $TS_ADMIN_KEY" \
          -H 'Content-Type: application/json' \
          -d '{}'

        curl -s -X PUT "$TS_URL/databases/main/topics/orders/queues/large-orders" \
          -H "Authorization: Bearer $TS_ADMIN_KEY" \
          -H 'Content-Type: application/json' \
          -d '{"filter":{"country":["BR","PT"],"total.amount":{"gte":1000}}}'

        curl -s -X POST "$TS_URL/databases/main/topics/orders/publish" \
          -H "Authorization: Bearer $TS_KEY" \
          -H 'Content-Type: application/json' \
          -d '{"body":{"order":"o_1","country":"BR","total":{"amount":1200}}}'

        {
          "queues": [
            { "queue": "emails", "id": "01JFMSG1...", "duplicate": false },
            { "queue": "large-orders", "id": "01JFMSG2...", "duplicate": false }
          ]
        }
        """;

    public const string Replace = """
        curl -s -X POST "$TS_URL/databases/main/queues/reminders/send" \
          -H "Authorization: Bearer $TS_KEY" \
          -H 'Content-Type: application/json' \
          -d '{
            "body": { "cart": "c_1", "items": 3 },
            "delayMs": 3600000,
            "deduplicationId": "cart:c_1",
            "onDuplicate": "replace"
          }'

        {"id":"01JFMSG2...","duplicate":false,"replaced":"01JFMSG1..."}

        curl -s -X DELETE "$TS_URL/databases/main/queues/reminders/messages/01JFMSG2..." \
          -H "Authorization: Bearer $TS_KEY"

        {"id":"01JFMSG2..."}
        """;

    public const string Settings = """
        curl -s -X PATCH "$TS_URL/databases/main/queues/emails" \
          -H "Authorization: Bearer $TS_ADMIN_KEY" \
          -H 'Content-Type: application/json' \
          -d '{
            "deduplicationSeconds": 3600,
            "contentDeduplication": true,
            "maxInFlight": 50,
            "rateLimit": { "messages": 100, "seconds": 1 }
          }'

        curl -s -X PATCH "$TS_URL/databases/main/queues/emails" \
          -H "Authorization: Bearer $TS_ADMIN_KEY" \
          -H 'Content-Type: application/json' \
          -d '{"paused":true}'
        """;

    public const string AckAndReceive = """
        curl -s -X POST "$TS_URL/databases/main/queues/emails/receive" \
          -H "Authorization: Bearer $TS_KEY" \
          -H 'Content-Type: application/json' \
          -d '{
            "limit": 250,
            "waitMs": 20000,
            "ack": [{ "id": "01JFMSG1...", "lease": "<lease-1>" }]
          }'

        {"acknowledged":1,"lost":[],"messages":[]}
        """;

    public static readonly IReadOnlyList<DocsCodeTab> Topics =
    [
        new("TypeScript", "TypeScript", """
            import { createClient } from "terrascale";

            type Order = { order: string; country: string; total: number };

            const db = createClient({
              url: process.env.TS_URL!,
              apiKey: process.env.TS_KEY!,
            }).db("main");
            const orders = db.topic<Order>("orders");

            await orders.subscribe("emails");
            await orders.subscribe("large-orders", {
              filter: { country: ["BR", "PT"], total: { gte: 1000 } },
            });

            const published = await orders.publish(
              { order: "o_1", country: "BR", total: 1200 },
              { deduplicationId: "o_1", priority: 5 },
            );
            if (!published.ok) throw published.error;
            console.log(published.data.queues.map((copy) => copy.queue));
            """),
        new(".NET", "C#", """
            using TerraScale;

            [TerraScaleDocument]
            public sealed record Order(string Id, string Country, int Total);

            using var client = new TerraScaleClient(new TerraScaleClientOptions
            {
                BaseUrl = new Uri(Environment.GetEnvironmentVariable("TS_URL")!),
                ApiKey = Environment.GetEnvironmentVariable("TS_KEY")!,
            });
            var orders = client.Database("main").Topic("orders");

            await orders.SubscribeAsync("emails");
            await orders.SubscribeAsync("large-orders", new Dictionary<string, object?>
            {
                ["country"] = new[] { "BR", "PT" },
                ["total"] = new Dictionary<string, object?> { ["gte"] = 1000 },
            });

            var published = await orders.PublishAsync(
                new Order("o_1", "BR", 1200),
                new QueueSendOptions(DeduplicationId: "o_1") { Priority = 5 });

            switch (published)
            {
                case TopicPublished ok:
                    Console.WriteLine(string.Join(", ", ok.Queues.Select(copy => copy.Queue)));
                    break;
                case ApiFailure error:
                    Console.Error.WriteLine($"{error.StatusCode} {error.Code}: {error.Message}");
                    break;
            }
            """),
        new("Go", "Go", """
            orders := client.DB("main").Topic("orders")

            if _, err := orders.Subscribe(ctx, "emails", nil); err != nil {
                return err
            }
            if _, err := orders.Subscribe(ctx, "large-orders", terrascale.TopicFilter{
                "country": []string{"BR", "PT"},
                "total":   map[string]any{"gte": 1000},
            }); err != nil {
                return err
            }

            published, err := orders.Publish(
                ctx,
                map[string]any{"order": "o_1", "country": "BR", "total": 1200},
                &terrascale.SendOptions{DeduplicationID: "o_1", Priority: 5},
            )
            if err != nil {
                return err
            }
            for _, delivery := range published.Queues {
                fmt.Println(delivery.Queue, delivery.ID)
            }
            """),
        new("Rust", "Rust", """
            use serde_json::json;
            use terrascale_sdk::SendOptions;

            let orders = client.db("main").topic("orders");

            orders.subscribe("emails", None, None).await?;
            let filter = json!({ "country": ["BR", "PT"], "total": { "gte": 1000 } });
            orders.subscribe("large-orders", Some(&filter), None).await?;

            let published = orders
                .publish(
                    &json!({ "order": "o_1", "country": "BR", "total": 1200 }),
                    Some(&SendOptions {
                        deduplication_id: Some("o_1".into()),
                        priority: 5,
                        ..Default::default()
                    }),
                    None,
                )
                .await?;
            for delivery in &published.queues {
                println!("{} {}", delivery.queue, delivery.id);
            }
            """),
        new("Python", "Python", """
            orders = client.db("main").topic("orders")

            orders.subscribe("emails")
            orders.subscribe(
                "large-orders",
                filter={"country": ["BR", "PT"], "total": {"gte": 1000}},
            )

            published = orders.publish(
                {"order": "o_1", "country": "BR", "total": 1200},
                deduplication_id="o_1",
                priority=5,
            )
            print([delivery.queue for delivery in published])
            """),
        new("Kotlin", "Kotlin", """
            import kotlinx.serialization.json.buildJsonObject
            import kotlinx.serialization.json.put
            import kotlinx.serialization.json.putJsonObject
            import tech.terrascale.sdk.QueueSendOptions

            val orders = client.db("main").topic("orders")

            orders.subscribe("emails")
            orders.subscribe("large-orders", buildJsonObject {
                put("country", "BR")
                putJsonObject("total") { put("gte", 1000) }
            })

            val published = orders.publish(
                buildJsonObject {
                    put("order", "o_1")
                    put("country", "BR")
                    put("total", 1200)
                },
                QueueSendOptions(deduplicationId = "o_1", priority = 5),
            )
            println(published.queues.map { it.queue })
            """),
        new("Dart", "Dart", """
            import 'package:terrascale/terrascale.dart';

            final orders = client.db('main').topic('orders');

            await orders.subscribe('emails');
            await orders.subscribe('large-orders', filter: {
              'country': ['BR', 'PT'],
              'total': {'gte': 1000},
            });

            final published = await orders.publish(
              {'order': 'o_1', 'country': 'BR', 'total': 1200},
              options: const QueueSendOptions(deduplicationId: 'o_1', priority: 5),
            );
            print(published.map((delivery) => delivery.queue).toList());
            """),
        new("Swift", "Swift", """
            import TerraScale

            let orders = client.db("main").topic("orders")

            _ = try await orders.subscribe("emails")
            _ = try await orders.subscribe("large-orders", filter: [
                "country": .string("BR"),
                "total": .object(["gte": .int(1000)]),
            ])

            let published = try await orders.publish(
                .object(["order": .string("o_1"), "country": .string("BR"), "total": .int(1200)]),
                options: QueueSendOptions(deduplicationId: "o_1", priority: 5)
            )
            print(published.queues.map(\.queue))
            """),
        new("Blood", "Blood", """
            @derive(std.Json, Eq, Show)
            pub struct Order {
                pub order: str
                pub country: str
            }

            @derive(std.Json)
            pub struct OnlyBrazil {
                pub country: str
            }

            let orders: terrascale.Topic<Order> = db.topic("orders")
            let _ = orders.subscribe("emails")?
            let _ = orders.subscribe_filtered("brazil-orders", OnlyBrazil { country: "BR" })?

            let published = orders.publish(
                Order { order: "o_1", country: "BR" },
                terrascale.QueueSendOptions { deduplication_id: .Some("o_1"), priority: .Some(5) },
            )?
            """),
    ];
}
