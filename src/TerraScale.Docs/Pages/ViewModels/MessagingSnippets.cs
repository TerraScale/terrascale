namespace TerraScale.Docs.Pages.ViewModels;

public static class MessagingSnippets
{
    public const string QueueSend = """
        curl -s -X POST "$TS_URL/databases/main/queues/emails/send" \
          -H "Authorization: Bearer $TS_KEY" \
          -H 'Content-Type: application/json' \
          -d '{
            "body": { "to": "ada@example.com", "template": "welcome" },
            "delayMs": 60000,
            "deduplicationId": "welcome:ada",
            "group": "user:ada"
          }'

        {"id":"01JFMSG...","duplicate":false}
        """;

    public const string QueueBatch = """
        {
          "messages": [
            { "body": { "invoice": "inv_1" }, "group": "account:7" },
            { "body": { "invoice": "inv_2" }, "group": "account:7" },
            { "body": { "report": "weekly" }, "deliverAt": "2026-12-15T08:00:00Z" }
          ]
        }

        {
          "messages": [
            { "id": "01JFMSG1...", "duplicate": false },
            { "id": "01JFMSG2...", "duplicate": false },
            { "id": "01JFMSG3...", "duplicate": false }
          ]
        }
        """;

    public const string QueueReceive = """
        curl -s -X POST "$TS_URL/databases/main/queues/emails/receive" \
          -H "Authorization: Bearer $TS_KEY" \
          -H 'Content-Type: application/json' \
          -d '{"limit":10,"waitMs":20000,"visibilitySeconds":60}'

        {
          "messages": [
            {
              "id": "01JFMSG...",
              "body": { "to": "ada@example.com", "template": "welcome" },
              "group": "user:ada",
              "attempt": 1,
              "enqueuedAt": "2026-12-14T10:00:00Z",
              "lease": "<lease>",
              "expiresAt": "2026-12-14T10:02:00Z"
            }
          ]
        }
        """;

    public const string QueueSettle = """
        POST /databases/main/queues/emails/ack
        {"id":"01JFMSG...","lease":"<lease>"}
        → {"id":"01JFMSG..."}

        POST /databases/main/queues/emails/retry
        {"id":"01JFMSG...","lease":"<lease>","delayMs":30000,"error":"smtp timeout"}

        POST /databases/main/queues/emails/extend
        {"id":"01JFMSG...","lease":"<lease>","visibilitySeconds":120}
        → {"id":"01JFMSG...","expiresAt":"2026-12-14T10:04:00Z"}
        """;

    public const string QueueWorker = """
        while (true) {
          const res = await fetch(`${TS_URL}/databases/main/queues/emails/receive`, {
            method: "POST",
            headers: { authorization: `Bearer ${TS_KEY}`, "content-type": "application/json" },
            body: JSON.stringify({ limit: 10, waitMs: 20000 }),
          });
          if (!res.ok) { await sleep(1000); continue; }
          const { messages } = await res.json();
          for (const m of messages) {
            const action = (await sendEmail(m.body)) ? "ack" : "retry";
            await fetch(`${TS_URL}/databases/main/queues/emails/${action}`, {
              method: "POST",
              headers: { authorization: `Bearer ${TS_KEY}`, "content-type": "application/json" },
              body: JSON.stringify({ id: m.id, lease: m.lease }),
            });
          }
        }
        """;

    public const string QueueStats = """
        {
          "queues": [
            {
              "name": "emails",
              "ready": 12,
              "delayed": 3,
              "inFlight": 10,
              "dead": 1,
              "expiredLeases": 2,
              "oldestReadyAt": "2026-12-14T09:58:12Z",
              "oldestExpiredLeaseAt": "2026-12-14T09:58:30Z",
              "lastReceivedAt": "2026-12-14T10:00:00Z",
              "maxAttempts": 5,
              "visibilitySeconds": 30,
              "enqueued": 4210,
              "acknowledged": 4184
            }
          ]
        }
        """;

    public const string QueueDead = """
        curl -s "$TS_URL/databases/main/queues/emails/messages?state=dead&limit=50" -H "Authorization: Bearer $TS_KEY"

        {"messages":[{"id":"01JFMSG...","body":{"to":"bad@"},"state":"dead","attempt":5,"enqueuedAt":"2026-12-14T09:00:00Z","dueAt":"2026-12-14T09:02:00Z","lastError":"smtp timeout","deadReason":"max_attempts"}]}

        curl -s -X POST "$TS_URL/databases/main/queues/emails/replay" \
          -H "Authorization: Bearer $TS_ADMIN_KEY" \
          -H 'Content-Type: application/json' \
          -d '{"ids":["01JFMSG..."]}'

        {"replayed":1,"notFound":[]}

        curl -s -X POST "$TS_URL/databases/main/queues/emails/purge" \
          -H "Authorization: Bearer $TS_ADMIN_KEY" \
          -H 'Content-Type: application/json' \
          -d '{"state":"dead"}'

        {"purged":1}
        """;

    public const string TransactionEnqueue = """
        {
          "operations": [
            { "op": "Create", "collection": "orders", "id": "ord_9", "data": { "total": 4200, "status": "paid" } },
            { "op": "Enqueue", "collection": "fulfilment", "data": { "body": { "orderId": "ord_9" }, "deduplicationId": "ord_9", "group": "ord_9" } }
          ]
        }

        {
          "results": [
            { "op": "Create", "collection": "orders", "id": "ord_9", "document": { "id": "ord_9", "createdAt": "...", "updatedAt": "...", "data": { "total": 4200, "status": "paid" } } },
            { "op": "Enqueue", "collection": "fulfilment", "id": "01JFMSG..." }
          ]
        }
        """;
    public const string TypeScript = """
        const sent = await db.queue("emails").send({ order: "o1" });
        if (!sent.ok) throw sent.error;
        """;

    public const string Dotnet = """"
        var job = System.Text.Json.JsonElement.Parse("""{"order":"o1"}""");
        var sent = await db.Queue("emails").SendAsync(job);
        if (sent is ApiFailure error) Console.Error.WriteLine(error);
        """";

    public const string Rust = """
        let job = serde_json::json!({ "order": "o1" });
        db.queue("emails").send(&job, None, None).await?;
        """;

    public const string Go = """
        job := map[string]string{"order": "o1"}
        _, err := db.Queue("emails").Send(ctx, job, nil)
        return err
        """;
}
