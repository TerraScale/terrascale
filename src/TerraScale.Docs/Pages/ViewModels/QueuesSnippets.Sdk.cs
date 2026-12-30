using TerraScale.Ui.Runtime;

namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class QueuesSnippets
{
    public static readonly IReadOnlyList<DocsCodeTab> Produce =
    [
        new("TypeScript", "TypeScript", """
            import { createClient } from "terrascale";

            type EmailJob = { to: string; template: string };

            const client = createClient({
              url: process.env.TS_URL!,
              apiKey: process.env.TS_KEY!,
            });
            const emails = client.db("main").queue<EmailJob>("emails");

            const sent = await emails.send(
              { to: "ada@example.com", template: "welcome" },
              {
                deduplicationId: "welcome:ada",
                group: "user:ada",
                delayMs: 60_000,
              },
            );
            if (!sent.ok) throw sent.error;
            console.log(sent.data.id, sent.data.duplicate);
            """),
        new(".NET", "C#", """
            using TerraScale;

            [TerraScaleDocument]
            public sealed record EmailJob(string To, string Template);

            using var client = new TerraScaleClient(new TerraScaleClientOptions
            {
                BaseUrl = new Uri(Environment.GetEnvironmentVariable("TS_URL")!),
                ApiKey = Environment.GetEnvironmentVariable("TS_KEY")!,
            });
            var emails = client.Database("main").Queue("emails");

            var sent = await emails.SendAsync(
                new EmailJob("ada@example.com", "welcome"),
                new QueueSendOptions(
                    Delay: TimeSpan.FromMinutes(1),
                    DeduplicationId: "welcome:ada",
                    Group: "user:ada"));

            switch (sent)
            {
                case QueueSent ok:
                    Console.WriteLine($"{ok.Id} duplicate={ok.Duplicate}");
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
            emails := client.DB("main").Queue("emails")

            sent, err := emails.Send(
                ctx,
                map[string]string{"to": "ada@example.com", "template": "welcome"},
                &terrascale.SendOptions{
                    Delay:           time.Minute,
                    DeduplicationID: "welcome:ada",
                    Group:           "user:ada",
                },
            )
            if err != nil {
                return err
            }
            fmt.Println(sent.ID, sent.Duplicate)
            """),
        new("Rust", "Rust", """
            use std::time::Duration;
            use serde_json::json;
            use terrascale_sdk::{ClientOptions, SendOptions, TerraScaleClient};

            let options = ClientOptions::new(std::env::var("TS_URL")?)
                .api_key(std::env::var("TS_KEY")?);
            let client = TerraScaleClient::new(options)?;
            let emails = client.db("main").queue("emails");

            let sent = emails
                .send(
                    &json!({ "to": "ada@example.com", "template": "welcome" }),
                    Some(&SendOptions {
                        delay: Some(Duration::from_secs(60)),
                        deduplication_id: Some("welcome:ada".into()),
                        group: Some("user:ada".into()),
                        ..Default::default()
                    }),
                    None,
                )
                .await?;
            println!("{} duplicate={}", sent.id, sent.duplicate);
            """),
        new("Python", "Python", """
            import os
            from terrascale import TerraScaleClient

            with TerraScaleClient(
                os.environ["TS_URL"],
                api_key=os.environ["TS_KEY"],
            ) as client:
                emails = client.db("main").queue("emails")
                sent = emails.send(
                    {"to": "ada@example.com", "template": "welcome"},
                    delay_ms=60_000,
                    deduplication_id="welcome:ada",
                    group="user:ada",
                )
                print(sent.id, sent.duplicate)
            """),
        new("Kotlin", "Kotlin", """
            import kotlinx.serialization.Serializable
            import tech.terrascale.sdk.QueueSendOptions
            import tech.terrascale.sdk.TerraScaleClient

            @Serializable
            data class EmailJob(val to: String, val template: String)

            val client = TerraScaleClient(
                url = "https://terrascale.tech",
                tokenProvider = { fetchSessionTokenFromYourBackend() },
            )
            val emails = client.db("main", projectId = projectId).queue("emails", EmailJob.serializer())

            val sent = emails.send(
                EmailJob(to = "ada@example.com", template = "welcome"),
                QueueSendOptions(
                    delayMs = 60_000L,
                    deduplicationId = "welcome:ada",
                    group = "user:ada",
                ),
            )
            println("${sent.id} duplicate=${sent.duplicate}")
            """),
        new("Dart", "Dart", """
            import 'package:terrascale/terrascale.dart';

            final client = TerraScaleClient(
              url: 'https://terrascale.tech',
              getToken: (_) => fetchSessionTokenFromYourBackend(),
            );
            final emails = client.db('main', projectId: projectId).queue('emails');

            final sent = await emails.send(
              {'to': 'ada@example.com', 'template': 'welcome'},
              options: const QueueSendOptions(
                delayMs: 60000,
                deduplicationId: 'welcome:ada',
                group: 'user:ada',
              ),
            );
            print('${sent.id} duplicate=${sent.duplicate}');
            """),
        new("Swift", "Swift", """
            import TerraScale

            let client = try TerraScaleClient(
                url: "https://terrascale.tech",
                tokenProvider: { _ in try await fetchSessionTokenFromYourBackend() }
            )
            let emails = client.db("main", projectId: projectId).queue("emails")

            let sent = try await emails.send(
                .object(["to": .string("ada@example.com"), "template": .string("welcome")]),
                options: QueueSendOptions(
                    delayMs: 60_000,
                    deduplicationId: "welcome:ada",
                    group: "user:ada"
                )
            )
            print("\(sent.id) duplicate=\(sent.duplicate)")
            """),
        new("Blood", "Blood", """
            @derive(std.Json, Eq, Show)
            pub struct EmailJob {
                pub to: str
                pub template: str
            }

            let emails: terrascale.Queue<EmailJob> = db.queue("emails")
            let sent = emails.send(
                EmailJob { to: "ada@example.com", template: "welcome" },
                terrascale.QueueSendOptions {
                    delay_ms: .Some(60_000),
                    deduplication_id: .Some("welcome:ada"),
                    group: .Some("user:ada"),
                },
            )?
            """),
    ];

    public static readonly IReadOnlyList<DocsCodeTab> Consume =
    [
        new("TypeScript", "TypeScript", """
            const controller = new AbortController();

            const result = await emails.consume(
              async (message) => {
                await sendEmailOnce(message.id, message.body);
                return "ack";
              },
              {
                concurrency: 4,
                waitMs: 20_000,
                autoExtend: true,
                signal: controller.signal,
                onError: (err) => console.error(err.code, err.message),
              },
            );
            if (!result.ok) throw result.error;
            console.log(result.data.acknowledged, result.data.retried, result.data.leaseLost);
            """),
        new(".NET", "C#", """
            var outcome = await emails.ConsumeAsync<EmailJob>(
                async (job, delivery, token) =>
                {
                    if (job is null)
                    {
                        return QueueDecisions.Ack;
                    }
                    await SendEmailOnceAsync(delivery.Id, job, token);
                    return QueueDecisions.Ack;
                },
                new QueueConsumeOptions
                {
                    Concurrency = 4,
                    Wait = TimeSpan.FromSeconds(20),
                    AutoExtend = true,
                    OnError = err => Console.Error.WriteLine($"{err.Code}: {err.Message}"),
                },
                cancellationToken);

            switch (outcome)
            {
                case QueueConsumeSummary summary:
                    Console.WriteLine($"ack={summary.Acknowledged} retry={summary.Retried} lost={summary.LeaseLost}");
                    break;
                case ApiFailure error:
                    Console.Error.WriteLine($"{error.StatusCode} {error.Code}: {error.Message}");
                    break;
            }
            """),
        new("Go", "Go", """
            err = emails.Consume(
                ctx,
                func(ctx context.Context, delivery *terrascale.QueueDelivery) error {
                    var job map[string]string
                    if err := delivery.Decode(&job); err != nil {
                        return err
                    }
                    return sendEmailOnce(ctx, delivery.ID, job)
                },
                &terrascale.ConsumeOptions{
                    Batch:       10,
                    Concurrency: 4,
                    Wait:        20 * time.Second,
                    OnError: func(err error) {
                        log.Println("queue error:", err)
                    },
                },
            )
            if err != nil && !errors.Is(err, context.Canceled) {
                return err
            }
            """),
        new("Rust", "Rust", """
            use std::time::Duration;
            use serde::Deserialize;
            use terrascale_sdk::{ConsumeOptions, QueueDelivery};

            #[derive(Deserialize)]
            struct EmailJob {
                to: String,
                template: String,
            }

            emails
                .consume(
                    |delivery: QueueDelivery<EmailJob>| async move {
                        send_email_once(&delivery.id, &delivery.body).await
                    },
                    ConsumeOptions {
                        batch: Some(10),
                        concurrency: Some(4),
                        wait: Some(Duration::from_secs(20)),
                        ..Default::default()
                    },
                )
                .await?;
            """),
        new("Python", "Python", """
            import threading

            stop = threading.Event()

            def handle(message):
                send_email_once(message.id, message.body)
                return "ack"

            summary = emails.consume(
                handle,
                concurrency=4,
                wait_ms=20_000,
                auto_extend=True,
                stop_event=stop,
                on_error=lambda err: print(err.code, err.message),
            )
            print(summary.acknowledged, summary.retried, summary.lease_lost)
            """),
        new("Kotlin", "Kotlin", """
            import tech.terrascale.sdk.QueueConsumeOptions
            import tech.terrascale.sdk.QueueDecision

            val summary = emails.consume(
                options = QueueConsumeOptions(
                    concurrency = 4,
                    waitMs = 20_000L,
                    autoExtend = true,
                    onError = { err -> println("${err.code}: ${err.message}") },
                ),
            ) { message ->
                sendEmailOnce(message.id, message.body)
                QueueDecision.Ack
            }
            println("ack=${summary.acknowledged} retry=${summary.retried} lost=${summary.leaseLost}")
            """),
        new("Dart", "Dart", """
            final cancel = QueueCancelToken();

            final summary = await emails.consume(
              (message) async {
                await sendEmailOnce(message.id, message.body);
                return QueueDecision.ack;
              },
              options: QueueConsumeOptions(
                cancelToken: cancel,
                concurrency: 4,
                waitMs: 20000,
                autoExtend: true,
                onError: (err) => print('${err.code}: ${err.message}'),
              ),
            );
            print('ack=${summary.acknowledged} retry=${summary.retried} lost=${summary.leaseLost}');
            """),
        new("Swift", "Swift", """
            let summary = try await emails.consume(
                options: QueueConsumeOptions(
                    concurrency: 4,
                    waitMs: 20_000,
                    autoExtend: true,
                    onError: { err in print("\(err.code): \(err.message)") }
                )
            ) { message in
                try await sendEmailOnce(id: message.id, body: message.body)
                return .ack
            }
            print("ack=\(summary.acknowledged) retry=\(summary.retried) lost=\(summary.leaseLost)")
            """),
        new("Blood", "Blood", """
            let stop = std.sync.Mutex.new(false)
            let result = try emails.consume_until(
                terrascale.ConsumeOptions {
                    concurrency: 4,
                    wait_ms: 20_000,
                    auto_extend: true,
                },
                stop,
                { delivery =>
                    send_email_once(delivery.id, delivery.body)
                    .Ok(.Ack)
                },
            )
            let _ = std.sync.Mutex.into_inner(move stop)
            let summary = result?
            """),
    ];

    public static readonly IReadOnlyList<DocsCodeTab> AckInTransaction =
    [
        new("TypeScript", "TypeScript", """
            const db = client.db("main");
            const received = await db.queue("jobs").receive({ limit: 1 });
            if (!received.ok) throw received.error;

            const message = received.data[0];
            if (message) {
              const committed = await db
                .beginTransaction()
                .upsert("processed", message.id, { done: true })
                .ack("jobs", message.id, message.lease)
                .commit();
              if (!committed.ok && committed.error.code !== "lease_lost") {
                throw committed.error;
              }
            }
            """),
        new(".NET", "C#", """
            var db = client.Database("main");
            var received = await db.Queue("jobs").ReceiveAsync(new QueueReceiveOptions(Limit: 1));
            if (received is QueueReceiveResponse { Messages: [var message] })
            {
                var committed = await db
                    .Transaction()
                    .Upsert("processed", message.Id, new System.Text.Json.Nodes.JsonObject { ["done"] = true })
                    .Ack("jobs", message.Id, message.Lease)
                    .CommitAsync();
                if (committed is ApiFailure { Code: not "lease_lost" } error)
                {
                    Console.Error.WriteLine($"{error.StatusCode} {error.Code}: {error.Message}");
                }
            }
            """),
        new("Go", "Go", """
            db := client.DB("main")
            limit := 1
            messages, err := db.Queue("jobs").Receive(ctx, &terrascale.ReceiveOptions{Limit: &limit})
            if err != nil {
                return err
            }
            if len(messages) > 0 {
                msg := messages[0]
                _, err = db.Transaction(ctx, func(tx *terrascale.TransactionBuilder) error {
                    tx.Upsert("processed", msg.ID, map[string]any{"done": true}).
                        Ack("jobs", msg.ID, msg.Lease)
                    return nil
                })
                if err != nil {
                    var sdkErr *terrascale.SdkError
                    if !errors.As(err, &sdkErr) || sdkErr.Code != "lease_lost" {
                        return err
                    }
                }
            }
            """),
        new("Rust", "Rust", """
            let db = client.db("main");
            let messages = db.queue("jobs").receive::<serde_json::Value>(&terrascale_sdk::ReceiveOptions::default(), None).await?;
            if let Some(msg) = messages.first() {
                let result = db
                    .begin_transaction()
                    .upsert("processed", &msg.id, &serde_json::json!({ "done": true }))
                    .ack("jobs", &msg.id, &msg.lease)
                    .commit(None)
                    .await;
                if let Err(err) = result {
                    if err.code != "lease_lost" {
                        return Err(err);
                    }
                }
            }
            """),
        new("Python", "Python", """
            db = client.db("main")
            messages = db.queue("jobs").receive(limit=1)
            if messages:
                msg = messages[0]
                try:
                    (
                        db.begin_transaction()
                        .upsert("processed", msg.id, {"done": True})
                        .ack("jobs", msg.id, msg.lease)
                        .commit()
                    )
                except Exception as err:
                    if getattr(err, "code", None) != "lease_lost":
                        raise
            """),
        new("Kotlin", "Kotlin", """
            import kotlinx.serialization.json.buildJsonObject
            import kotlinx.serialization.json.put
            import tech.terrascale.sdk.QUEUE_CODE_LEASE_LOST
            import tech.terrascale.sdk.TerraScaleError
            import tech.terrascale.sdk.TransactionOperation

            val db = client.db("main")
            val messages = db.queue("jobs").receive()
            val message = messages.firstOrNull()
            if (message != null) {
                try {
                    db.transaction(
                        listOf(
                            TransactionOperation(
                                op = tech.terrascale.sdk.TransactionOpKind.UPSERT,
                                collection = "processed",
                                id = message.id,
                                data = buildJsonObject { put("done", true) },
                            ),
                            TransactionOperation.ack("jobs", message.id, message.lease),
                        ),
                    )
                } catch (err: TerraScaleError) {
                    if (err.code != QUEUE_CODE_LEASE_LOST) throw err
                }
            }
            """),
        new("Dart", "Dart", """
            final db = client.db('main');
            final messages = await db.queue('jobs').receive();
            if (messages.isNotEmpty) {
              final message = messages.first;
              try {
                await db.transaction([
                  TransactionOperation(
                    op: TransactionOpKind.upsert,
                    collection: 'processed',
                    id: message.id,
                    data: <String, Object?>{'done': true},
                  ),
                  TransactionOperation.ack(
                    queue: 'jobs',
                    id: message.id,
                    lease: message.lease,
                  ),
                ]);
              } on TerraScaleError catch (err) {
                if (err.code != queueCodeLeaseLost) rethrow;
              }
            }
            """),
        new("Swift", "Swift", """
            let db = client.db("main")
            let messages = try await db.queue("jobs").receive()
            if let message = messages.first {
                do {
                    _ = try await db.transaction([
                        TransactionOperation(
                            op: .upsert,
                            collection: "processed",
                            id: message.id,
                            data: .object(["done": .bool(true)])
                        ),
                        .ack(queue: "jobs", id: message.id, lease: message.lease),
                    ])
                } catch let error as TerraScaleError where error.code == terraScaleQueueCodeLeaseLost {
                }
            }
            """),
        new("Blood", "Blood", """
            let db = client.db("main")
            let jobs: terrascale.Queue<std.json.Value> = db.queue("jobs")
            let messages = jobs.receive(terrascale.QueueReceiveOptions { limit: .Some(1) })?
            if messages.len() > 0 {
                let msg = messages[0]
                let tx = db.transaction()
                tx.upsert("processed", msg.id, DoneDoc { done: true })?
                tx.ack("jobs", msg.id, msg.lease)?
                let _ = tx.commit()?
            }
            """),
    ];
}
