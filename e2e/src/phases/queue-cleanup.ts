import { arr, equal, obj, ok, type JsonObject } from "../assert.ts";
import { expectJson, type HttpClient, type HttpResponse } from "../http.ts";
import type { Step } from "../runner.ts";

export type QueueCalls = {
  readonly http: HttpClient;
  readonly step: Step;
  readonly base: string;
  readonly token: string;
  readonly tenant: { readonly projectId: string; readonly userToken: string };
  readonly post: (path: string, json: unknown) => Promise<HttpResponse>;
  readonly patch: (path: string, json: unknown) => Promise<HttpResponse>;
  readonly stats: (queue: string) => Promise<JsonObject>;
};

export async function queueCleanupStep({ http, step, base, token, tenant, post, patch, stats }: QueueCalls): Promise<void> {
  const receive = async (label: string): Promise<readonly JsonObject[]> =>
    arr(expectJson(await post("/queues/tidy/receive", {}), 200, label)["messages"], label).map((item, i) => obj(item, `${label}[${i}]`));
  const receiveOne = async (label: string): Promise<JsonObject> => {
    const messages = await receive(label);
    equal(messages.length, 1, `${label} count`);
    return messages[0]!;
  };
  await step("queue: dead messages are counted by reason and deleted by age, and expired ones are dropped on request", async () => {
    const reasons = async () => expectJson(await http.get(`${base}/queues/tidy?deadReasons=true`, { token }), 200, "dead reasons")["deadReasons"];
    expectJson(await patch("/queues/tidy", { maxAttempts: 1 }), 200, "PATCH tidy");
    const expiring = (count: number) => post("/queues/tidy/batch", { messages: Array.from({ length: count }, (_, i) => ({ body: { i }, expiresInMs: 1_000 })) });
    expectJson(await expiring(3), 200, "send expiring");
    await new Promise((resolve) => setTimeout(resolve, 1_100));
    equal(await receive("expired"), [], "expired messages are not delivered");
    equal(await reasons(), { expired: 3 }, "expired messages are counted");
    await new Promise((resolve) => setTimeout(resolve, 1_500));
    expectJson(await patch("/queues/tidy", { visibilitySeconds: 1 }), 200, "short lease");
    expectJson(await post("/queues/tidy/send", { body: { late: true } }), 200, "send late");
    await receiveOne("take late");
    await new Promise((resolve) => setTimeout(resolve, 1_100));
    equal(await receive("late again"), [], "one attempt only");
    equal(await reasons(), { expired: 3, max_attempts: 1 }, "counted by reason");
    ok(!("deadReasons" in (await stats("tidy"))), "reasons are counted only when asked for");
    for (const body of [{ state: "ready", olderThanSeconds: 1 }, { state: "dead", olderThanSeconds: 0 }, { state: "dead", limit: 0 }]) {
      equal((await http.post(`${base}/queues/tidy/purge`, body, { token })).status, 400, `refused ${JSON.stringify(body)}`);
    }
    equal(expectJson(await post("/queues/tidy/purge", { state: "dead", olderThanSeconds: 3600 }), 200, "purge old"), { purged: 0 }, "nothing is an hour old");
    equal(expectJson(await post("/queues/tidy/purge", { state: "dead", olderThanSeconds: 2, limit: 2 }), 200, "purge two"), { purged: 2, more: true }, "at most the limit");
    equal(expectJson(await post("/queues/tidy/purge", { state: "dead", olderThanSeconds: 2, limit: 2 }), 200, "purge rest"), { purged: 1 }, "the rest");
    equal(await reasons(), { max_attempts: 1 }, "the recent one stays");
    equal(expectJson(await patch("/queues/tidy", { dropExpired: true, visibilitySeconds: 60 }), 200, "drop expired")["dropExpired"], true, "the setting is reported");
    for (let i = 0; i < 3; i++) expectJson(await expiring(100), 200, "send expiring");
    expectJson(await post("/queues/tidy/send", { body: { fresh: true } }), 200, "send fresh");
    await new Promise((resolve) => setTimeout(resolve, 1_100));
    const fresh = await receiveOne("receive fresh");
    equal(fresh["body"], { fresh: true }, "expired messages do not hold up the next one");
    const after = await stats("tidy");
    equal([after["ready"], after["inFlight"], after["dead"]], [0, 1, 1], "dropped messages leave no trace in the counts");
    expectJson(await post("/queues/tidy/ack", { id: fresh["id"], lease: fresh["lease"] }), 200, "ack fresh before console cleanup");

    const cookie = `ts_session=${tenant.userToken}`;
    const query = `projectId=${tenant.projectId}&db=qdb&queue=tidy&tab=dead`;
    const page = await http.get(`/app/queues?${query}`, { headers: { cookie } });
    ok(page.status === 200 && page.text.includes("Dead letters by reason") && page.text.includes("queue-purge-days"), "the console shows the reason counts and age filter");
    const purge = (days: string, confirmName: string) => http.form(`/app/_/queues/purge?${query}`, {
      db: "qdb", queue: "tidy", state: "dead-by-age", olderThanDays: days, limit: "10", confirmName,
    }, { headers: { cookie, origin: http.baseUrl, "datastar-request": "true" } });
    ok((await purge("", "tidy")).text.includes("Choose an age"), "an empty age cannot purge all messages");
    ok((await purge("7", "wrong")).text.includes("Type tidy"), "a purge requires the queue name");
    ok((await purge("7", "tidy")).text.includes("Removed 0 from tidy"), "the console preserves recent dead letters");
    equal(await reasons(), { max_attempts: 1 }, "the recent dead letter remains after console cleanup");
  });
}
