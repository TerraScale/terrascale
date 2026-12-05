import { randomUUID } from "node:crypto";
import fs from "node:fs";
import { arr, equal, isObject, num, ok, str, type JsonObject } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, type HttpClient, type HttpResponse } from "../http.ts";
import type { Step } from "../runner.ts";
import { checkoutEvent, signature, subscriptionEvent } from "./billing.ts";
import { createProject, delay, expectError, freshUser, toDoc } from "./support.ts";

const stripeId = (prefix: string): string => `${prefix}_${randomUUID().replaceAll("-", "").slice(0, 16)}`;

const postWebhook = async (http: HttpClient, payload: string, label: string): Promise<void> => {
  const res = await http.send("POST", "/billing/webhook", { body: payload, contentType: "application/json", headers: { "stripe-signature": signature(payload) } });
  equal(expectJson(res, 200, label)["received"], true, `${label} received`);
};

const openStream = async (http: HttpClient, path: string, sessionToken: string): Promise<{ status: number; type: string }> => {
  const res = await fetch(`${http.baseUrl}${path}`, {
    headers: { cookie: `ts_session=${sessionToken}`, accept: "text/event-stream" },
    signal: AbortSignal.timeout(15_000),
  });
  const result = { status: res.status, type: res.headers.get("content-type") ?? "" };
  await res.body?.cancel().catch(() => undefined);
  return result;
};

const endpointRequests = (body: JsonObject, group: string): number => {
  const match = arr(body["endpoints"], "analytics.endpoints").find((item) => isObject(item) && item["endpointGroup"] === group);
  return isObject(match) ? num(match["requests"], `${group}.requests`) : 0;
};

async function pollUntil<T>(probe: () => Promise<T>, done: (value: T) => boolean, timeoutMs: number): Promise<T> {
  const deadline = Date.now() + timeoutMs;
  let value = await probe();
  while (!done(value) && Date.now() < deadline) {
    await delay(500);
    value = await probe();
  }
  return value;
}

export async function signoffSteps(ctx: Context, step: Step): Promise<void> {
  const { http } = ctx;

  await step("ready: 12 concurrent GET /ready all return 200 and leave no probe files behind", async () => {
    const results = await Promise.all(Array.from({ length: 12 }, () => http.get("/ready")));
    const statuses = results.map((res) => res.status);
    ok(statuses.every((status) => status === 200), `concurrent /ready must never flap to 503: ${statuses.join(",")}`);
    const leftovers = fs.readdirSync(ctx.dataDir).filter((name) => name.startsWith(".ready-probe"));
    equal(leftovers, [], "readiness probe files left in the data directory");
  });

  await step("metering: mixed-case /Projects/{id}/Databases/... writes are metered and analysed like lowercase paths", async () => {
    const user = await freshUser(http, "casing");
    const projectId = await createProject(http, user.token, "casing_proj");
    expectJson(await http.post(`/projects/${projectId}/databases`, { name: "casedb" }, { token: user.token }), 201, "POST casedb");
    expectJson(await http.post(`/projects/${projectId}/databases/casedb/collections`, { name: "items", mode: "Schemaless" }, { token: user.token }), 201, "POST items");
    await delay(1_500);
    const usage = async (): Promise<number> =>
      num(expectJson(await http.get(`/projects/${projectId}/usage`, { token: user.token }), 200, "GET /usage")["monthlyRequests"], "monthlyRequests");
    const before = await usage();
    for (let i = 1; i <= 5; i += 1) {
      expectJson(await http.post(`/Projects/${projectId}/Databases/casedb/Collections/items/Documents`, { id: `c${i}`, n: i }, { token: user.token }), 201, `POST mixed-case c${i}`);
    }
    const after = await pollUntil(usage, (value) => value >= before + 5, 15_000);
    ok(after >= before + 5, `mixed-case writes must count toward monthlyRequests (before ${before}, after ${after})`);
    const analytics = await pollUntil(
      async () => expectJson(await http.get(`/projects/${projectId}/analytics?range=1h`, { token: user.token }), 200, "GET /analytics"),
      (body) => endpointRequests(body, "documents") >= 5,
      15_000,
    );
    ok(endpointRequests(analytics, "documents") >= 5, `mixed-case writes must land in the documents group: ${JSON.stringify(analytics["endpoints"])}`);
  });

  await step("tiering: cold databases hydrate transparently for GET /indexes, If-Match PATCH/DELETE and bulk/update", async () => {
    const user = await freshUser(http, "cold-apis");
    const token = { token: user.token };
    const projectId = await createProject(http, user.token, "cold_apis");
    const base = `/projects/${projectId}/databases/coldapi`;
    expectJson(await http.post(`/projects/${projectId}/databases`, { name: "coldapi" }, token), 201, "POST coldapi");
    expectJson(await http.post(`${base}/collections`, { name: "rows", mode: "Schemaless" }, token), 201, "POST rows");
    const docs = [];
    for (let i = 1; i <= 3; i += 1) {
      docs.push(toDoc(expectJson(await http.post(`${base}/collections/rows/documents`, { id: `r${i}`, status: "open", n: i }, token), 201, `POST r${i}`), `r${i}`));
    }
    expectJson(await http.post(`${base}/collections/rows/indexes`, { name: "idx_rows_n", fields: ["n"] }, token), 201, "POST rows/indexes");
    const evict = async (label: string): Promise<void> =>
      equal(expectJson(await http.post(`${base}/evict`, {}, token), 200, `POST evict ${label}`)["tier"], "cold", `tier after evict ${label}`);
    await evict("before indexes");
    const listed = expectJson(await http.get(`${base}/collections/rows/indexes`, token), 200, "GET cold rows/indexes");
    ok(arr(listed["items"], "indexes.items").some((item) => isObject(item) && item["name"] === "idx_rows_n"), `cold GET /indexes must list idx_rows_n: ${JSON.stringify(listed)}`);
    await evict("before If-Match PATCH");
    const first = docs[0];
    ok(first !== undefined, "r1 was not created");
    const patch: HttpResponse = await http.send("PATCH", `${base}/collections/rows/documents/r1`, { token: user.token, json: { title: "patched cold" }, headers: { "if-match": first.updatedAt } });
    equal(toDoc(expectJson(patch, 200, "PATCH cold r1 If-Match"), "r1 patched").data["title"], "patched cold", "r1 title after cold PATCH");
    await evict("before bulk/update");
    const bulk = expectJson(await http.post(`${base}/collections/rows/bulk/update`, { where: { op: "Eq", field: "status", value: "open" }, set: { status: "done" } }, token), 200, "POST cold bulk/update");
    equal(bulk["matched"], 3, "cold bulk/update matched");
    const r3 = toDoc(expectJson(await http.get(`${base}/collections/rows/documents/r3`, token), 200, "GET r3"), "r3");
    await evict("before If-Match DELETE");
    expectJson(await http.send("DELETE", `${base}/collections/rows/documents/r3`, { token: user.token, headers: { "if-match": r3.updatedAt } }), 200, "DELETE cold r3 If-Match");
    const remaining = expectJson(await http.post(`${base}/collections/rows/query`, { limit: 10 }, token), 200, "query after cold ops");
    equal(remaining["total"], 2, "rows left after cold conditional delete");
  });

  await step("dashboard: another user's projectId is refused on every live stream (404), the owner still streams", async () => {
    const owner = await freshUser(http, "stream-owner");
    const intruder = await freshUser(http, "stream-intruder");
    const projectId = await createProject(http, owner.token, "stream_owned");
    for (const tab of ["projects", "databases", "explorer", "keys", "analytics", "billing", "webhooks"]) {
      const denied = await openStream(http, `/app/_/stream/${tab}?projectId=${projectId}`, intruder.token);
      equal(denied.status, 404, `intruder stream ${tab} status`);
      ok(!denied.type.includes("text/event-stream"), `intruder stream ${tab} must not open an SSE stream (${denied.type})`);
    }
    const allowed = await openStream(http, `/app/_/stream/projects?projectId=${projectId}`, owner.token);
    equal(allowed.status, 200, "owner stream status");
    ok(allowed.type.includes("text/event-stream"), `owner stream must be SSE (${allowed.type})`);
  });

  await step("account: DELETE /auth/me with an active Stripe subscription returns 409 subscription_active when Stripe is not configured", async () => {
    const user = await freshUser(http, "sub-delete");
    const subscriptionId = stripeId("sub");
    const customerId = stripeId("cus");
    await postWebhook(http, checkoutEvent(user.id, "paid", subscriptionId, customerId), "paid checkout");
    const active = expectJson(await http.get("/billing/subscription", { token: user.token }), 200, "subscription after checkout");
    equal(active["status"], "active", "subscription status");
    equal(active["stripeSubscriptionId"], subscriptionId, "stripeSubscriptionId");
    const blocked = expectError(await http.delete("/auth/me", { token: user.token }), 409, "subscription_active", "DELETE /auth/me with active subscription");
    ok(str(blocked["message"], "message").includes("Cancel your active subscription"), "409 message explains the subscription block");
    expectJson(await http.get("/auth/me", { token: user.token }), 200, "GET /auth/me after blocked delete");
    await postWebhook(http, subscriptionEvent("customer.subscription.deleted", user.id, "canceled", subscriptionId, customerId, "pro"), "subscription deleted");
    expectJson(await http.delete("/auth/me", { token: user.token }), 200, "DELETE /auth/me after cancellation");
  });
}
