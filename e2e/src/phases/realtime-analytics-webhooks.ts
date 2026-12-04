import { arr, equal, field, isObject, num, obj, ok, str, type JsonObject } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus } from "../http.ts";
import { verifySignature, WebhookReceiver } from "../receiver.ts";
import type { Step } from "../runner.ts";
import { SseStream, type SseEvent } from "../sse.ts";
import { DatabaseFixture } from "./tiering-backups.ts";

type Change = {
  readonly eventId: string;
  readonly seq: number;
  readonly hlc: string;
  readonly eventType: string;
  readonly documentId: string;
  readonly document: unknown;
};

const eventIdPattern = /^([0-9]+):([0-9]+)$/;

const hlcPattern = /"hlc"\s*:\s*"?([0-9]+)"?/;

const toChange = (event: SseEvent, label: string): Change => {
  const payload = obj(JSON.parse(event.data), `${label} payload`);
  const eventId = str(event.id, `${label} id`);
  const match = eventIdPattern.exec(eventId);
  ok(match !== null, `${label} id must be {seq}:{hlc}, got ${eventId}`);
  const seq = num(payload["seq"], `${label}.seq`);
  num(payload["hlc"], `${label}.hlc`);
  const hlc = str(hlcPattern.exec(event.data)?.[1], `${label} raw hlc`);
  equal(eventId, `${seq}:${hlc}`, `${label} id vs payload seq:hlc`);
  equal(event.event, payload["eventType"], `${label} SSE event name`);
  return {
    eventId,
    seq,
    hlc,
    eventType: str(payload["eventType"], `${label}.eventType`),
    documentId: str(payload["documentId"], `${label}.documentId`),
    document: payload["document"],
  };
};

const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

export async function realtimeOpsPhase(ctx: Context, step: Step): Promise<void> {
  const { http } = ctx;
  let fx: DatabaseFixture | undefined;
  const use = (): DatabaseFixture => {
    ok(fx !== undefined, "realtime database bootstrap did not complete");
    return fx;
  };
  let projectId = "";
  let sessionToken = "";
  let lastEventId = "";
  const eventsUrl = (): string => `${http.baseUrl}${use().base}/collections/feed/events`;
  const auth = (): Record<string, string> => ({ authorization: `Bearer ${use().token}` });

  await step("bootstrap database livedb with schemaless feed collection", async () => {
    fx = await DatabaseFixture.create(ctx, "livedb");
    await fx.createCollection("feed", "Schemaless");
    const { a } = await ctx.ensureProjects();
    projectId = a.id;
    sessionToken = (await ctx.ensureSession()).token;
  });

  await step("realtime: SSE /events streams insert, update and delete with unwrapped documents and {seq}:{hlc} ids", async () => {
    const stream = await SseStream.open(eventsUrl(), auth());
    try {
      equal(stream.status, 200, `GET /events status (${stream.failure ?? ""})`);
      ok((stream.headers.get("content-type") ?? "").startsWith("text/event-stream"), "events content-type must be text/event-stream");
      await stream.until(() => stream.comments.includes("subscribed"), 5_000, "subscribed comment");
      await use().insert("feed", { id: "f1", title: "first", n: 1 });
      expectJson(await use().patch("/collections/feed/documents/f1", { n: 2 }), 200, "PATCH f1");
      expectStatus(await use().delete("/collections/feed/documents/f1"), 200, "DELETE f1");
      const changes = (await stream.take(3, 10_000, "three live changes")).map((event, i) => toChange(event, `live[${i}]`));
      equal(changes.map((c) => c.eventType), ["insert", "update", "delete"], "live event types");
      equal(changes.map((c) => c.documentId), ["f1", "f1", "f1"], "live document ids");
      equal(changes[0]?.document, { title: "first", n: 1 }, "insert document is the unwrapped data object");
      equal(changes[1]?.document, { title: "first", n: 2 }, "update document is the unwrapped data object");
      ok(changes[2]?.document === undefined || changes[2].document === null, "delete events carry no document");
      ok(changes.every((c, i) => i === 0 || c.seq > (changes[i - 1]?.seq ?? Infinity)), "live seqs must be strictly increasing");
      lastEventId = changes[2]?.eventId ?? "";
    } finally {
      stream.close();
    }
  });

  await step("realtime: reconnect with Last-Event-ID catches up exactly the missed inserts, zero gaps and zero duplicates", async () => {
    await use().insert("feed", { id: "f2", title: "missed one" });
    await use().insert("feed", { id: "f3", title: "missed two" });
    const stream = await SseStream.open(eventsUrl(), { ...auth(), "last-event-id": lastEventId });
    try {
      equal(stream.status, 200, `GET /events resume status (${stream.failure ?? ""})`);
      const caught = (await stream.take(2, 10_000, "catch-up events")).map((event, i) => toChange(event, `catchup[${i}]`));
      equal(caught.map((c) => [c.eventType, c.documentId]), [["insert", "f2"], ["insert", "f3"]], "catch-up events");
      equal(caught.map((c) => c.document), [{ title: "missed one" }, { title: "missed two" }], "catch-up documents");
      await use().insert("feed", { id: "f4", title: "live after resume" });
      await stream.take(3, 10_000, "live event after catch-up");
      await delay(300);
      const all = stream.events.map((event, i) => toChange(event, `resumed[${i}]`));
      equal(all.map((c) => c.documentId), ["f2", "f3", "f4"], "resumed stream must contain f2, f3, f4 exactly once");
      ok(all.every((c, i) => i === 0 || c.seq > (all[i - 1]?.seq ?? Infinity)), "resumed seqs must be strictly increasing");
      const lastSeq = Number(eventIdPattern.exec(lastEventId)?.[1]);
      ok((all[0]?.seq ?? 0) > lastSeq, "first catch-up seq must follow Last-Event-ID");
    } finally {
      stream.close();
    }
  });

  await step("analytics: GET /analytics?range=1h reports flushed requests, latency, endpoints and hot storage", async () => {
    await delay(1_500);
    let body: JsonObject = {};
    const deadline = Date.now() + 15_000;
    while (Date.now() < deadline) {
      body = expectJson(await http.get(`/projects/${projectId}/analytics?range=1h`, { token: sessionToken }), 200, "GET /analytics");
      if (num(field(body, "totals.requests", "analytics"), "totals.requests") > 0 && num(field(body, "storage.hotDbBytes", "analytics"), "hotDbBytes") > 0) {
        break;
      }
      await delay(500);
    }
    equal(body["range"], "1h", "analytics.range");
    ok(num(field(body, "totals.requests", "analytics"), "totals.requests") > 0, "analytics totals.requests must be > 0");
    const latency = obj(field(body, "totals.latencyMs", "analytics"), "totals.latencyMs");
    ok(num(latency["p50"], "p50") > 0 && num(latency["p95"], "p95") > 0 && num(latency["p99"], "p99") > 0, `latency percentiles must be non-zero: ${JSON.stringify(latency)}`);
    const endpoints = arr(body["endpoints"], "analytics.endpoints");
    ok(endpoints.length > 0, "analytics endpoint breakdown must not be empty");
    ok(endpoints.every((item) => isObject(item) && typeof item["endpointGroup"] === "string"), "endpoint breakdown items need endpointGroup");
    ok(num(field(body, "storage.hotDbBytes", "analytics"), "storage.hotDbBytes") > 0, "storage.hotDbBytes must be > 0");
  });

  await step("analytics: GET /metrics/summary and GET /usage report real PN-counter metering", async () => {
    const summary = expectJson(await http.get(`/projects/${projectId}/metrics/summary`, { token: sessionToken }), 200, "GET /metrics/summary");
    ok(num(summary["requests"], "summary.requests") > 0, "summary.requests must be > 0");
    ok(num(summary["p95Ms"], "summary.p95Ms") > 0, "summary.p95Ms must be > 0");
    ok(num(summary["hotDbBytes"], "summary.hotDbBytes") > 0, "summary.hotDbBytes must be > 0");
    const usage = expectJson(await http.get(`/projects/${projectId}/usage`, { token: sessionToken }), 200, "GET /usage");
    ok(num(usage["monthlyRequests"], "usage.monthlyRequests") > 0, "usage.monthlyRequests must be > 0");
  });

  const receiver = await WebhookReceiver.start();
  try {
    let webhookId = "";
    let secret = "";
    const hooks = `/projects/${projectId}/webhooks`;
    const token = { token: sessionToken };

    await step("webhooks: POST /webhooks rejects the cloud metadata SSRF target (400)", async () => {
      const res = await http.post(hooks, { url: "http://169.254.169.254/latest/meta-data", events: ["document.created"] }, token);
      expectStatus(res, 400, "POST /webhooks metadata URL");
    });

    await step("webhooks: create returns whsec_ once and GET omits it", async () => {
      const created = expectJson(await http.post(hooks, { url: receiver.url, events: ["document.created"], description: "e2e" }, token), 201, "POST /webhooks");
      webhookId = str(created["id"], "webhook.id");
      secret = str(created["secret"], "webhook.secret");
      ok(secret.startsWith("whsec_"), `webhook secret must start with whsec_, got ${secret.slice(0, 8)}`);
      const fetched = expectJson(await http.get(`${hooks}/${webhookId}`, token), 200, "GET /webhooks/{id}");
      ok(!("secret" in fetched), "GET /webhooks/{id} must not reveal the secret");
      ok(!JSON.stringify(fetched).includes(secret), "GET /webhooks/{id} must not contain the secret value");
      ok(str(fetched["secretPrefix"], "secretPrefix").startsWith("whsec_"), "secretPrefix must start with whsec_");
    });

    await step("webhooks: POST /test delivers one signed ping (attemptCount 1, maxAttempts 1, HTTP 200)", async () => {
      const delivery = expectJson(await http.post(`${hooks}/${webhookId}/test`, {}, token), 200, "POST /webhooks/{id}/test");
      equal(delivery["attemptCount"], 1, "test.attemptCount");
      equal(delivery["maxAttempts"], 1, "test.maxAttempts");
      equal(delivery["lastStatusCode"], 200, "test.lastStatusCode");
      equal(delivery["status"], "delivered", "test.status");
      const ping = await receiver.waitFor((hook) => hook.headers["x-terrascale-event"] === "webhook.ping", 5_000, "ping");
      ok(verifySignature(secret, ping.headers["x-terrascale-signature"], ping.body), "ping X-TerraScale-Signature must verify as HMAC-SHA256 over t.{body}");
      ok(!verifySignature(`${secret}x`, ping.headers["x-terrascale-signature"], ping.body), "signature must not verify with the wrong secret");
      equal(obj(JSON.parse(ping.body), "ping body")["type"], "webhook.ping", "ping body type");
    });

    await step("webhooks: inserting a document delivers a signed document.created event", async () => {
      await use().insert("feed", { id: "hook_doc", title: "deliver me" });
      const hook = await receiver.waitFor(
        (h) => h.headers["x-terrascale-event"] === "document.created" && h.body.includes("hook_doc"),
        15_000,
        "document.created",
      );
      ok(verifySignature(secret, hook.headers["x-terrascale-signature"], hook.body), "document.created signature must verify");
      const body = obj(JSON.parse(hook.body), "document.created body");
      equal(body["type"], "document.created", "event.type");
      equal(body["projectId"], projectId, "event.projectId");
      equal(field(body, "data.documentId", "event"), "hook_doc", "event.data.documentId");
      equal(field(body, "data.collection", "event"), "feed", "event.data.collection");
      equal(field(body, "data.database", "event"), "livedb", "event.data.database");
    });

    await step("webhooks: GET /deliveries?limit=1 returns exactly one item", async () => {
      const body = expectJson(await http.get(`${hooks}/${webhookId}/deliveries?limit=1`, token), 200, "GET deliveries");
      const items = arr(body["deliveries"], "deliveries");
      equal(items.length, 1, "deliveries?limit=1 length");
      equal(obj(items[0], "delivery[0]")["webhookId"], webhookId, "delivery.webhookId");
    });

    await step("webhooks: DELETE /webhooks/{id} removes the webhook", async () => {
      expectStatus(await http.delete(`${hooks}/${webhookId}`, token), 200, "DELETE /webhooks/{id}");
      expectStatus(await http.get(`${hooks}/${webhookId}`, token), 404, "GET deleted webhook");
    });
  } finally {
    await receiver.close();
  }
}
