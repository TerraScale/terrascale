import { createHmac, timingSafeEqual } from "node:crypto";
import { arr, equal, field, isObject, num, obj, ok, str, type JsonObject } from "../assert.ts";
import { expectJson, expectStatus, type HttpClient } from "../http.ts";
import { WebhookReceiver, type ReceivedHook } from "../receiver.ts";
import type { Step } from "../runner.ts";
import { serverFeatures, serverLimits } from "../server.ts";
import { SseStream } from "../sse.ts";
import { createKey, createProject, delay, expectError, freshUser, type FreshUser } from "./support.ts";

const signaturesOf = (header: string | string[] | undefined): { timestamp: string; signatures: string[] } => {
  ok(typeof header === "string", "X-TerraScale-Signature header must be present");
  const parts = header.split(",").map((part) => part.trim());
  const timestamp = parts.find((p) => p.startsWith("t="))?.slice(2) ?? "";
  return { timestamp, signatures: parts.filter((p) => p.startsWith("v1=")).map((p) => p.slice(3)) };
};

const signedBy = (secret: string, timestamp: string, signature: string, body: string): boolean => {
  if (!/^[0-9a-f]{64}$/.test(signature)) {
    return false;
  }
  const expected = createHmac("sha256", secret).update(`${timestamp}.${body}`).digest();
  return timingSafeEqual(expected, Buffer.from(signature, "hex"));
};

const hookBody = (hook: ReceivedHook): JsonObject => obj(JSON.parse(hook.body), "webhook body");

const changeOf = (data: string): JsonObject => obj(JSON.parse(data), "change payload");

export async function webhookSteps(http: HttpClient, step: Step): Promise<void> {
  const receiver = await WebhookReceiver.start();
  try {
    let user: FreshUser | undefined;
    let projectId = "";
    let webhookId = "";
    let oldSecret = "";
    let newSecret = "";
    const token = (): string => {
      ok(user !== undefined, "webhook user bootstrap did not complete");
      return user.token;
    };
    const hooks = (): string => `/projects/${projectId}/webhooks`;

    await step("webhooks: database.created and database.deleted lifecycle events are delivered and signed", async () => {
      user = await freshUser(http, "hooks-adv");
      projectId = await createProject(http, user.token, "hooks_adv");
      const created = expectJson(
        await http.post(hooks(), { url: receiver.url, events: ["database.created", "database.deleted", "document.created"] }, { token: token() }),
        201,
        "POST webhook",
      );
      webhookId = str(created["id"], "webhook.id");
      oldSecret = str(created["secret"], "webhook.secret");
      expectJson(await http.post(`/projects/${projectId}/databases`, { name: "lifedb" }, { token: token() }), 201, "POST lifedb");
      const createdHook = await receiver.waitFor((h) => h.headers["x-terrascale-event"] === "database.created" && h.body.includes("lifedb"), 15_000, "database.created");
      const sig = signaturesOf(createdHook.headers["x-terrascale-signature"]);
      equal(sig.signatures.length, 1, "single signature before rotation");
      ok(signedBy(oldSecret, sig.timestamp, sig.signatures[0] ?? "", createdHook.body), "database.created signature");
      equal(field(hookBody(createdHook), "data.database", "database.created"), "lifedb", "database.created data.database");
      equal(hookBody(createdHook)["projectId"], projectId, "database.created projectId");
      expectJson(await http.delete(`/projects/${projectId}/databases/lifedb`, { token: token() }), 200, "DELETE lifedb");
      const deletedHook = await receiver.waitFor((h) => h.headers["x-terrascale-event"] === "database.deleted" && h.body.includes("lifedb"), 15_000, "database.deleted");
      equal(field(hookBody(deletedHook), "data.database", "database.deleted"), "lifedb", "database.deleted data.database");
    });

    await step("webhooks: rotate-secret signs deliveries with both v1=new,v1=old during the overlap window", async () => {
      const rotated = expectJson(await http.post(`${hooks()}/${webhookId}/rotate-secret`, {}, { token: token() }), 200, "POST rotate-secret");
      equal(rotated["id"], webhookId, "rotated.id");
      newSecret = str(rotated["secret"], "rotated.secret");
      ok(newSecret.startsWith("whsec_") && newSecret !== oldSecret, "rotation must issue a new whsec_ secret");
      ok(Date.parse(str(rotated["previousSecretExpiresAt"], "previousSecretExpiresAt")) > Date.now(), "previous secret must stay valid for an overlap window");
      const fetched = expectJson(await http.get(`${hooks()}/${webhookId}`, { token: token() }), 200, "GET webhook after rotation");
      ok(!JSON.stringify(fetched).includes(newSecret), "GET must not leak the rotated secret");
      expectJson(await http.post(`/projects/${projectId}/databases`, { name: "rotdb" }, { token: token() }), 201, "POST rotdb");
      const hook = await receiver.waitFor((h) => h.headers["x-terrascale-event"] === "database.created" && h.body.includes("rotdb"), 15_000, "rotated database.created");
      const sig = signaturesOf(hook.headers["x-terrascale-signature"]);
      equal(sig.signatures.length, 2, `dual signature header ${String(hook.headers["x-terrascale-signature"])}`);
      ok(signedBy(newSecret, sig.timestamp, sig.signatures[0] ?? "", hook.body), "first v1 must verify with the new secret");
      ok(signedBy(oldSecret, sig.timestamp, sig.signatures[1] ?? "", hook.body), "second v1 must verify with the previous secret");
    });

    await step("webhooks: POST /deliveries/{id}/redeliver re-sends the same event with a fresh signature", async () => {
      const listed = expectJson(await http.get(`${hooks()}/${webhookId}/deliveries?limit=20`, { token: token() }), 200, "GET deliveries");
      const deliveries = arr(listed["deliveries"], "deliveries").map((d, i) => obj(d, `delivery ${i}`));
      const original = deliveries.find((d) => d["eventType"] === "database.created" && d["status"] === "delivered");
      ok(original !== undefined, `a delivered database.created delivery must exist: ${JSON.stringify(deliveries.map((d) => [d["eventType"], d["status"]]))}`);
      const deliveryId = str(original["id"], "delivery.id");
      const eventId = str(original["eventId"], "delivery.eventId");
      const before = receiver.received.length;
      const redelivered = await http.post(`${hooks()}/${webhookId}/deliveries/${deliveryId}/redeliver`, {}, { token: token() });
      ok(redelivered.status === 200 || redelivered.status === 202, `redeliver must be 200/202, got ${redelivered.status} ${redelivered.text.slice(0, 300)}`);
      const info = obj(redelivered.body, "redelivery body");
      equal(info["eventId"], eventId, "redelivery keeps the event id");
      equal(info["webhookId"], webhookId, "redelivery webhookId");
      const again = await receiver.waitFor((h) => receiver.received.indexOf(h) >= before && h.body.includes(eventId), 15_000, "redelivered event");
      const sig = signaturesOf(again.headers["x-terrascale-signature"]);
      ok(signedBy(newSecret, sig.timestamp, sig.signatures[0] ?? "", again.body), "redelivery signed with the current secret");
      expectError(await http.post(`${hooks()}/${webhookId}/deliveries/dlv_missing/redeliver`, {}, { token: token() }), 404, "webhook_not_found", "redeliver unknown delivery");
    });
  } finally {
    await receiver.close();
  }
}

export async function realtimeScopeSteps(http: HttpClient, step: Step): Promise<void> {
  let user: FreshUser | undefined;
  let projectId = "";
  let keySecret = "";
  let keyId = "";
  const token = (): string => {
    ok(user !== undefined, "realtime user bootstrap did not complete");
    return user.token;
  };
  const doc = (db: string, collection: string): string => `/projects/${projectId}/databases/${db}/collections/${collection}/documents`;

  await step("realtime: database-scoped /databases/{db}/events?events=insert streams inserts from every collection only", async () => {
    user = await freshUser(http, "rt-scope");
    projectId = await createProject(http, user.token, "rt_scope");
    const key = await createKey(http, user.token, projectId, "rt-key");
    keySecret = key.secret;
    keyId = key.id;
    for (const db of ["rtdb1", "rtdb2"]) {
      expectJson(await http.post(`/projects/${projectId}/databases`, { name: db }, { token: token() }), 201, `POST ${db}`);
      for (const c of ["alpha", "beta"]) {
        expectJson(await http.post(`/projects/${projectId}/databases/${db}/collections`, { name: c, mode: "Schemaless" }, { token: token() }), 201, `POST ${db}/${c}`);
      }
    }
    const stream = await SseStream.open(`${http.baseUrl}/projects/${projectId}/databases/rtdb1/events?events=insert`, { authorization: `Bearer ${keySecret}` });
    try {
      equal(stream.status, 200, `db events status (${stream.failure ?? ""})`);
      await stream.until(() => stream.comments.includes("subscribed"), 5_000, "db subscribed");
      expectJson(await http.post(doc("rtdb1", "alpha"), { id: "a1", v: 1 }, { token: keySecret }), 201, "insert rtdb1/alpha a1");
      expectJson(await http.send("PATCH", `${doc("rtdb1", "alpha")}/a1`, { token: keySecret, json: { v: 2 } }), 200, "update a1");
      expectJson(await http.post(doc("rtdb2", "alpha"), { id: "other", v: 1 }, { token: keySecret }), 201, "insert rtdb2 other");
      expectJson(await http.post(doc("rtdb1", "beta"), { id: "b1", v: 1 }, { token: keySecret }), 201, "insert rtdb1/beta b1");
      expectStatus(await http.delete(`${doc("rtdb1", "alpha")}/a1`, { token: keySecret }), 200, "delete a1");
      await stream.take(2, 10_000, "two db-scoped inserts");
      await delay(400);
      const changes = stream.events.map((e) => changeOf(e.data));
      equal(changes.map((c) => [c["eventType"], c["database"], c["collection"], c["documentId"]]), [
        ["insert", "rtdb1", "alpha", "a1"],
        ["insert", "rtdb1", "beta", "b1"],
      ], "db-scoped filtered events");
    } finally {
      stream.close();
    }
    expectError(await http.get(`/projects/${projectId}/databases/rtdb1/events?events=bogus`, { token: keySecret }), 400, "invalid_events", "unknown events filter");
  });

  await step("realtime: project-scoped /projects/{id}/events?events=insert fans in inserts across databases", async () => {
    const stream = await SseStream.open(`${http.baseUrl}/projects/${projectId}/events?events=insert`, { authorization: `Bearer ${keySecret}` });
    try {
      equal(stream.status, 200, `project events status (${stream.failure ?? ""})`);
      await stream.until(() => stream.comments.includes("subscribed"), 5_000, "project subscribed");
      expectJson(await http.post(doc("rtdb1", "alpha"), { id: "p1", v: 1 }, { token: keySecret }), 201, "insert rtdb1 p1");
      expectStatus(await http.delete(`${doc("rtdb1", "alpha")}/p1`, { token: keySecret }), 200, "delete p1");
      expectJson(await http.post(doc("rtdb2", "beta"), { id: "p2", v: 1 }, { token: keySecret }), 201, "insert rtdb2 p2");
      await stream.take(2, 10_000, "two project-scoped inserts");
      await delay(400);
      const changes = stream.events.map((e) => changeOf(e.data));
      equal(changes.map((c) => [c["eventType"], c["database"], c["documentId"]]), [
        ["insert", "rtdb1", "p1"],
        ["insert", "rtdb2", "p2"],
      ], "project-scoped filtered events");
    } finally {
      stream.close();
    }
  });

  await step("realtime: revoking the API key terminates its open SSE stream with a revoked event", async () => {
    const stream = await SseStream.open(`${http.baseUrl}/projects/${projectId}/databases/rtdb1/events`, { authorization: `Bearer ${keySecret}` });
    try {
      equal(stream.status, 200, `revocation stream status (${stream.failure ?? ""})`);
      await stream.until(() => stream.comments.includes("subscribed"), 5_000, "revocation subscribed");
      expectStatus(await http.delete(`/projects/${projectId}/keys/${keyId}`, { token: token() }), 200, "DELETE api key");
      await stream.until(() => stream.events.some((e) => e.event === "revoked"), 10_000, "revoked event");
      const ended = await stream.until(() => false, 5_000, "stream end").then(
        () => false,
        (error: unknown) => error instanceof Error && error.message.includes("stream ended"),
      );
      ok(ended, "server must close the stream after the revoked event");
    } finally {
      stream.close();
    }
    expectStatus(await http.get(`/projects/${projectId}/databases/rtdb1/events`, { token: keySecret }), 401, "revoked key cannot reconnect");
  });
}

export async function tieringDiscoverySteps(http: HttpClient, step: Step): Promise<void> {
  let user: FreshUser | undefined;
  let base = "";
  const token = (): string => {
    ok(user !== undefined, "tiering user bootstrap did not complete");
    return user.token;
  };

  await step("tiering: POST /hydrate brings a cold database back hot with every document intact", async () => {
    user = await freshUser(http, "cold-ops");
    const projectId = await createProject(http, user.token, "cold_ops");
    base = `/projects/${projectId}/databases/colddb`;
    expectJson(await http.post(`/projects/${projectId}/databases`, { name: "colddb" }, { token: token() }), 201, "POST colddb");
    expectJson(await http.post(`${base}/collections`, { name: "rows", mode: "Schemaless" }, { token: token() }), 201, "POST rows");
    for (let i = 0; i < 12; i += 1) {
      expectJson(await http.post(`${base}/collections/rows/documents`, { id: `r${i}`, n: i, memo: "cold tier ".repeat(20) }, { token: token() }), 201, `POST r${i}`);
    }
    equal(expectJson(await http.post(`${base}/evict`, {}, { token: token() }), 200, "POST evict")["tier"], "cold", "evicted tier");
    equal(expectJson(await http.get(base, { token: token() }), 200, "GET cold db")["tier"], "cold", "db info tier cold");
    const hydrated = expectJson(await http.post(`${base}/hydrate`, {}, { token: token() }), 200, "POST hydrate");
    equal(hydrated["tier"], "hot", "hydrate tier");
    equal(hydrated["hydrated"], true, "hydrate performed");
    ok(num(hydrated["rawBytes"], "hydrate rawBytes") > 0, "hydrate rawBytes");
    const again = expectJson(await http.post(`${base}/hydrate`, {}, { token: token() }), 200, "POST hydrate hot");
    equal(again["hydrated"], false, "hydrating a hot database is a no-op");
    equal(expectJson(await http.post(`${base}/collections/rows/query`, { limit: 100 }, { token: token() }), 200, "query after hydrate")["total"], 12, "rows after hydrate");
  });

  await step("tiering: deleting a cold database and recreating the same name never resurrects old documents", async () => {
    equal(expectJson(await http.post(`${base}/evict`, {}, { token: token() }), 200, "POST evict again")["tier"], "cold", "evicted again");
    equal(expectJson(await http.delete(base, { token: token() }), 200, "DELETE cold db")["deleted"], true, "cold db deleted");
    const projectPath = base.slice(0, base.lastIndexOf("/databases/"));
    expectJson(await http.post(`${projectPath}/databases`, { name: "colddb" }, { token: token() }), 201, "recreate colddb");
    const info = expectJson(await http.get(base, { token: token() }), 200, "GET recreated colddb");
    equal(info["collectionCount"], 0, "recreated collectionCount");
    equal(arr(expectJson(await http.get(`${base}/collections`, { token: token() }), 200, "GET collections")["items"], "collections").length, 0, "no collections resurrected");
    const ghost = await http.get(`${base}/collections/rows/documents/r0`, { token: token() });
    expectStatus(ghost, 404, "old document after recreate");
    ok(["collection_not_found", "document_not_found"].includes(String(obj(ghost.body, "ghost body")["code"])), `old document must be absent, got ${ghost.text}`);
    expectError(await http.post(`${base}/hydrate`, {}, { token: token() }), 409, "database_empty", "hydrate recreated db finds no stale cold snapshot");
    expectJson(await http.post(`${base}/collections`, { name: "rows", mode: "Schemaless" }, { token: token() }), 201, "POST rows again");
    equal(expectJson(await http.post(`${base}/collections/rows/query`, {}, { token: token() }), 200, "query recreated rows")["total"], 0, "zero resurrected documents");
  });

  await step("discovery: /discovery exposes live capabilities and limits without peer URLs", async () => {
    const body = expectJson(await http.get("/discovery"), 200, "GET /discovery");
    const caps = obj(body["capabilities"], "capabilities");
    equal(field(caps, "tiering.enabled", "caps"), serverFeatures.tieredEnabled === "true", "tiering.enabled");
    str(field(caps, "tiering.coldStore", "caps"), "tiering.coldStore");
    equal(field(caps, "realtime.enabled", "caps"), true, "realtime.enabled");
    equal(field(caps, "realtime.transport", "caps"), "sse", "realtime.transport");
    const events = arr(field(caps, "webhooks.events", "caps"), "webhooks.events");
    for (const event of ["document.created", "database.created", "database.deleted"]) {
      ok(events.includes(event), `webhooks.events must include ${event}`);
    }
    equal(field(caps, "limits.maxObjectBytes", "caps"), serverLimits.maxObjectBytes, "limits.maxObjectBytes");
    ok(num(field(caps, "limits.maxRequestBodyBytes", "caps"), "limits.maxRequestBodyBytes") > 0, "limits.maxRequestBodyBytes must be advertised");
    equal(field(caps, "limits.authRateLimitPerMinute", "caps"), serverLimits.authRateLimitPerMinute, "limits.authRateLimitPerMinute");
    equal(field(caps, "analytics.flushIntervalSeconds", "caps"), serverFeatures.metricsFlushIntervalSeconds, "analytics.flushIntervalSeconds");
    ok(arr(body["regions"], "regions").every((r) => isObject(r) && !("peerUrl" in r)), "regions must not expose peer URLs");
  });

  await step("health: /internal/metrics requires peer credentials (401 without or with a wrong secret)", async () => {
    expectError(await http.get("/internal/metrics"), 401, "unauthorized", "GET /internal/metrics anonymous");
    expectError(await http.get("/internal/metrics", { headers: { "x-terrascale-peer-secret": "definitely-wrong" } }), 401, "unauthorized", "GET /internal/metrics wrong secret");
    expectError(await http.get("/internal/metrics", { token: token() }), 401, "unauthorized", "GET /internal/metrics with a user session");
  });
}
