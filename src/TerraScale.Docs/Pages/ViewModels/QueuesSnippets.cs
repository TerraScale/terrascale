namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class QueuesSnippets
{
    public const string QuickstartSend = """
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

    public const string QuickstartBatch = """
        curl -s -X POST "$TS_URL/databases/main/queues/emails/batch" \
          -H "Authorization: Bearer $TS_KEY" \
          -H 'Content-Type: application/json' \
          -d '{
            "messages": [
              { "body": { "invoice": "inv_1" }, "group": "account:7" },
              { "body": { "invoice": "inv_2" }, "group": "account:7" },
              { "body": { "report": "weekly" }, "deliverAt": "2026-12-30T08:00:00Z" }
            ]
          }'

        {
          "messages": [
            { "id": "01JFMSG1...", "duplicate": false },
            { "id": "01JFMSG2...", "duplicate": false },
            { "id": "01JFMSG3...", "duplicate": false }
          ]
        }
        """;

    public const string QuickstartReceive = """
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
              "enqueuedAt": "2026-12-29T10:00:00Z",
              "lease": "<lease>",
              "expiresAt": "2026-12-29T10:01:00Z"
            }
          ]
        }
        """;

    public const string QuickstartSettle = """
        curl -s -X POST "$TS_URL/databases/main/queues/emails/ack" \
          -H "Authorization: Bearer $TS_KEY" \
          -H 'Content-Type: application/json' \
          -d '{"id":"01JFMSG...","lease":"<lease>"}'

        {"id":"01JFMSG..."}

        curl -s -X POST "$TS_URL/databases/main/queues/emails/retry" \
          -H "Authorization: Bearer $TS_KEY" \
          -H 'Content-Type: application/json' \
          -d '{"id":"01JFMSG...","lease":"<lease>","delayMs":30000,"error":"smtp timeout"}'

        {"id":"01JFMSG..."}

        curl -s -X POST "$TS_URL/databases/main/queues/emails/extend" \
          -H "Authorization: Bearer $TS_KEY" \
          -H 'Content-Type: application/json' \
          -d '{"id":"01JFMSG...","lease":"<lease>","visibilitySeconds":120}'

        {"id":"01JFMSG...","expiresAt":"2026-12-29T10:03:00Z"}
        """;

    public const string QuickstartAckBatch = """
        curl -s -X POST "$TS_URL/databases/main/queues/emails/ack/batch" \
          -H "Authorization: Bearer $TS_KEY" \
          -H 'Content-Type: application/json' \
          -d '{
            "messages": [
              { "id": "01JFMSG1...", "lease": "<lease-1>" },
              { "id": "01JFMSG2...", "lease": "<lease-2>" }
            ]
          }'

        {"acknowledged":1,"lost":["01JFMSG2..."]}
        """;

    public const string IdempotentHandler = """
        async function handle(message: QueueMessage<EmailJob>) {
          const tx = db
            .transaction()
            .create("processed_jobs", message.id, { handledAt: new Date().toISOString() })
            .update("emails", message.body.emailId, { status: "sent" });

          const committed = await tx.commit();
          if (!committed.ok) {
            if (committed.error.code === "unique_violation") return "ack";
            return { retryDelayMs: 5000 };
          }

          return "ack";
        }
        """;

    public const string StatsResponse = """
        {
          "queues": [
            {
              "name": "emails",
              "ready": 12,
              "delayed": 3,
              "inFlight": 10,
              "dead": 1,
              "expiredLeases": 2,
              "oldestReadyAt": "2026-12-29T09:58:12Z",
              "oldestExpiredLeaseAt": "2026-12-29T09:58:30Z",
              "lastReceivedAt": "2026-12-29T10:00:00Z",
              "maxAttempts": 5,
              "visibilitySeconds": 30,
              "enqueued": 4210,
              "acknowledged": 4184,
              "paused": false,
              "deduplicationSeconds": 86400,
              "contentDeduplication": false,
              "topics": [{ "topic": "orders" }]
            }
          ]
        }
        """;

    public const string DeadLetters = """
        curl -s "$TS_URL/databases/main/queues/emails/messages?state=dead&limit=50" \
          -H "Authorization: Bearer $TS_KEY"

        {"messages":[{"id":"01JFMSG...","body":{"to":"bad@"},"state":"dead","attempt":5,"enqueuedAt":"2026-12-29T09:00:00Z","dueAt":"2026-12-29T09:02:00Z","lastError":"smtp timeout","deadReason":"max_attempts"}]}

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

    public const string HttpWorker = """
        while (true) {
          const res = await fetch(`${TS_URL}/databases/main/queues/emails/receive`, {
            method: "POST",
            headers: {
              authorization: `Bearer ${TS_KEY}`,
              "content-type": "application/json",
            },
            body: JSON.stringify({ limit: 10, waitMs: 20000 }),
          });
          if (!res.ok) {
            await sleep(1000);
            continue;
          }
          const { messages } = await res.json();
          for (const message of messages) {
            const ok = await processEmail(message.body);
            const route = ok ? "ack" : "retry";
            const settled = await fetch(`${TS_URL}/databases/main/queues/emails/${route}`, {
              method: "POST",
              headers: {
                authorization: `Bearer ${TS_KEY}`,
                "content-type": "application/json",
              },
              body: JSON.stringify(
                ok
                  ? { id: message.id, lease: message.lease }
                  : { id: message.id, lease: message.lease, error: "delivery failed" },
              ),
            });
            if (settled.status === 409) continue;
          }
        }
        """;
}
