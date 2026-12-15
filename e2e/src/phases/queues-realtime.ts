import { arr, equal, num, obj, ok, str, type JsonObject } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson } from "../http.ts";
import type { Step } from "../runner.ts";
import { createTenant } from "../tenant.ts";

type Delivery = { readonly id: string; readonly lease: string; readonly attempt: number; readonly body: unknown };

type BunWebSocket = new (url: string, options: { readonly headers: Readonly<Record<string, string>> }) => WebSocket;

class Socket {
  readonly #ws: WebSocket;
  readonly #inbox: JsonObject[] = [];
  readonly #waiters = new Set<() => void>();
  readonly #opened: Promise<void>;

  constructor(url: string, token: string) {
    this.#ws = new (WebSocket as unknown as BunWebSocket)(url, { headers: { authorization: `Bearer ${token}` } });
    this.#opened = new Promise((resolve, reject) => {
      this.#ws.addEventListener("open", () => resolve(), { once: true });
      this.#ws.addEventListener("error", () => reject(new Error(`websocket ${url} failed to open`)), { once: true });
    });
    this.#ws.addEventListener("message", (event) => {
      this.#inbox.push(obj(JSON.parse(String(event.data)), "socket frame"));
      for (const wake of this.#waiters) wake();
    });
  }

  async send(frame: JsonObject): Promise<void> {
    await this.#opened;
    this.#ws.send(JSON.stringify(frame));
  }

  async next(label: string, match: (frame: JsonObject) => boolean, timeoutMs = 3_000): Promise<JsonObject> {
    const deadline = Date.now() + timeoutMs;
    for (;;) {
      const index = this.#inbox.findIndex(match);
      if (index >= 0) return this.#inbox.splice(index, 1)[0]!;
      const left = deadline - Date.now();
      if (left <= 0) throw new Error(`${label}: no matching frame within ${timeoutMs}ms (inbox ${JSON.stringify(this.#inbox).slice(0, 400)})`);
      await new Promise<void>((resolve) => {
        const done = (): void => {
          clearTimeout(timer);
          this.#waiters.delete(done);
          resolve();
        };
        const timer = setTimeout(done, left);
        this.#waiters.add(done);
      });
    }
  }

  close(): void {
    this.#ws.close();
  }
}

const single = (list: readonly Delivery[], label: string): Delivery => {
  equal(list.length, 1, `${label} count`);
  return list[0]!;
};

const presenceData = (frame: JsonObject, label: string): unknown[] =>
  arr(frame["data"], `${label}.data`).map((entry, i) => obj(entry, `${label}[${i}]`)["data"]);

export async function queuesRealtimePhase(ctx: Context, step: Step): Promise<void> {
  const { http } = ctx;
  const tenant = await createTenant(http, "queues", "qdb");
  const token = tenant.key;
  const base = "/databases/qdb";
  const post = (path: string, json: unknown) => http.post(`${base}${path}`, json, { token });
  const stats = async (queue: string): Promise<JsonObject> => {
    const body = expectJson(await http.get(`${base}/queues`, { token }), 200, "GET /queues");
    const found = arr(body["queues"], "queues").map((q, i) => obj(q, `queues[${i}]`)).find((q) => q["name"] === queue);
    ok(found !== undefined, `queue ${queue} must be listed`);
    return found;
  };
  const receive = async (queue: string, request: JsonObject, label: string): Promise<Delivery[]> =>
    arr(expectJson(await post(`/queues/${queue}/receive`, request), 200, label)["messages"], `${label}.messages`).map((m, i) => {
      const d = obj(m, `${label}[${i}]`);
      return { id: str(d["id"], `${label}[${i}].id`), lease: str(d["lease"], `${label}[${i}].lease`), attempt: num(d["attempt"], `${label}[${i}].attempt`), body: d["body"] };
    });

  await step("queue: transaction commits enqueue with documents and rolls both back together", async () => {
    expectJson(await post("/collections", { name: "orders", mode: "Schemaless" }), 201, "POST orders");
    const configured = expectJson(await post("/queues/jobs/configure", { maxAttempts: 3, visibilitySeconds: 30 }), 200, "configure jobs");
    equal(configured["maxAttempts"], 3, "jobs.maxAttempts");
    const commit = expectJson(await post("/transactions", {
      operations: [
        { op: "Create", collection: "orders", id: "o1", data: { total: 10 } },
        { op: "Enqueue", collection: "jobs", data: { body: { order: "o1" } } },
      ],
    }), 200, "tx commit");
    const enqueued = obj(arr(commit["results"], "tx.results")[1], "tx.results[1]");
    equal(enqueued["op"], "Enqueue", "tx result op");
    equal(enqueued["collection"], "jobs", "tx result collection");
    const committedId = str(enqueued["id"], "tx result id");
    const rollback = await post("/transactions", {
      operations: [
        { op: "Create", collection: "orders", id: "o2", data: { total: 20 } },
        { op: "Enqueue", collection: "jobs", data: { body: { order: "o2" } } },
        { op: "Create", collection: "orders", id: "o1", data: { total: 99 } },
      ],
    });
    equal(rollback.status, 409, `tx rollback status ${rollback.text.slice(0, 300)}`);
    expectJson(await http.get(`${base}/collections/orders/documents/o2`, { token }), 404, "o2 rolled back");
    equal((await stats("jobs"))["ready"], 1, "only committed message is ready");
    const [only] = await receive("jobs", { limit: 10 }, "receive jobs");
    equal(only?.id, committedId, "delivered message is the committed one");
    equal(only?.body, { order: "o1" }, "delivered body");
    equal(expectJson(await post("/queues/jobs/ack", { id: only.id, lease: only.lease }), 200, "ack jobs")["id"], committedId, "ack id");
  });

  await step("queue: deduplication id returns the original message once", async () => {
    const first = expectJson(await post("/queues/dedup/send", { body: { n: 1 }, deduplicationId: "pay-1" }), 200, "send pay-1");
    equal(first["duplicate"], false, "first send is new");
    const again = expectJson(await post("/queues/dedup/send", { body: { n: 2 }, deduplicationId: "pay-1" }), 200, "resend pay-1");
    equal(again, { id: first["id"], duplicate: true }, "resend is the same duplicate");
    const batch = expectJson(await post("/queues/dedup/batch", { messages: [{ body: { n: 3 }, deduplicationId: "pay-1" }, { body: { n: 4 } }] }), 200, "batch");
    const results = arr(batch["messages"], "batch.messages").map((m, i) => obj(m, `batch[${i}]`));
    equal(results.map((m) => m["duplicate"]), [true, false], "batch duplicate flags");
    equal(results[0]?.["id"], first["id"], "batch duplicate id");
    equal((await stats("dedup"))["ready"], 2, "dedup ready count");
  });

  await step("queue: concurrent receivers never claim the same message", async () => {
    const sent = expectJson(await post("/queues/race/batch", { messages: Array.from({ length: 40 }, (_, n) => ({ body: { n } })) }), 200, "batch race");
    const ids = arr(sent["messages"], "race ids").map((m, i) => str(obj(m, `race[${i}]`)["id"], `race[${i}].id`));
    const claims = (await Promise.all(Array.from({ length: 8 }, (_, i) => receive("race", { limit: 10 }, `racer ${i}`)))).flat();
    const claimed = claims.map((d) => d.id);
    equal(new Set(claimed).size, claimed.length, "no message claimed twice");
    equal(claimed.length, 40, "every message claimed exactly once");
    equal([...claimed].sort(), [...ids].sort(), "claimed set equals sent set");
    await Promise.all(claims.map(async (d) => expectJson(await post("/queues/race/ack", { id: d.id, lease: d.lease }), 200, `ack ${d.id}`)));
    const after = await stats("race");
    equal([after["ready"], after["inFlight"], after["acknowledged"]], [0, 0, 40], "race drained");
  });

  await step("queue: expired lease is lost, dead-lettered after max attempts, then replayed and acked", async () => {
    expectJson(await post("/queues/lease/configure", { maxAttempts: 2, visibilitySeconds: 1 }), 200, "configure lease");
    const { id } = expectJson(await post("/queues/lease/send", { body: { task: "x" }, group: "g" }), 200, "send lease");
    expectJson(await post("/queues/lease/send", { body: { task: "y" }, group: "g" }), 200, "send next in group");
    const first = single(await receive("lease", { limit: 2 }, "receive attempt 1"), "attempt 1");
    equal([first.id, first.attempt], [id, 1], "attempt 1");
    const second = single(await receive("lease", { waitMs: 5_000 }, "receive after lease expiry"), "attempt 2");
    equal([second.id, second.attempt], [id, 2], "attempt 2 after expiry");
    const lost = expectJson(await post("/queues/lease/ack", { id, lease: first.lease }), 409, "ack with expired lease");
    equal(lost["code"], "lease_lost", "lease_lost code");
    const extended = expectJson(await post("/queues/lease/extend", { id, lease: second.lease, visibilitySeconds: 10 }), 200, "extend");
    ok(Date.parse(str(extended["expiresAt"], "extend.expiresAt")) > Date.now() + 5_000, "extend pushes expiresAt");
    expectJson(await post("/queues/lease/retry", { id, lease: second.lease }), 200, "retry final attempt");
    const deadline = Date.now() + 3_000;
    let dead: readonly unknown[] = [];
    while (dead.length === 0 && Date.now() < deadline) {
      dead = arr(expectJson(await http.get(`${base}/queues/lease/dead`, { token }), 200, "GET dead")["messages"], "dead.messages");
      if (dead.length === 0) await receive("lease", { waitMs: 200 }, "drain lease");
    }
    equal(dead.map((m, i) => obj(m, `dead[${i}]`)["id"]), [id], "message is dead-lettered");
    equal((await stats("lease"))["dead"], 1, "dead count");
    const next = single(await receive("lease", {}, "next in group"), "next in group");
    equal(next.body, { task: "y" }, "dead letter unblocks next delivery");
    equal(expectJson(await post("/queues/lease/replay", { id }), 200, "replay")["id"], id, "replay id");
    equal(await receive("lease", {}, "check active group"), [], "replay respects the active lease in the group");
    expectJson(await post("/queues/lease/ack", { id: next.id, lease: next.lease }), 200, "ack group");
    const replayed = single(await receive("lease", {}, "receive replayed"), "replayed");
    equal([replayed.id, replayed.body], [id, { task: "x" }], "replayed delivery");
    expectJson(await post("/queues/lease/ack", { id, lease: replayed.lease }), 200, "ack replayed");
    const final = await stats("lease");
    equal([final["ready"], final["inFlight"], final["dead"]], [0, 0, 0], "lease queue empty");
  });

  await step("channels: websocket subscribe receives broadcasts and presence", async () => {
    const url = `${http.baseUrl.replace(/^http/, "ws")}${base}/channels/socket`;
    const alice = new Socket(url, token);
    const bob = new Socket(url, token);
    try {
      for (const [name, socket] of [["alice", alice], ["bob", bob]] as const) {
        await socket.send({ op: "subscribe", channel: "room:1" });
        await socket.next(`${name} subscribed`, (f) => f["op"] === "subscribed" && f["channel"] === "room:1");
      }
      await alice.send({ op: "track", channel: "room:1", data: { name: "alice" } });
      await bob.next("bob sees alice present", (f) => f["op"] === "presence" && presenceData(f, "presence").some((d) => obj(d, "presence data")["name"] === "alice"));
      expectJson(await post("/channels/room:1/broadcast", { event: "ping", data: { n: 1 } }), 200, "HTTP broadcast");
      for (const [name, socket] of [["alice", alice], ["bob", bob]] as const) {
        const frame = await socket.next(`${name} HTTP broadcast`, (f) => f["op"] === "broadcast" && f["event"] === "ping");
        equal([frame["channel"], frame["data"]], ["room:1", { n: 1 }], `${name} broadcast payload`);
      }
      await bob.send({ op: "broadcast", channel: "room:1", event: "chat", data: { text: "hi" } });
      equal((await alice.next("alice socket broadcast", (f) => f["op"] === "broadcast" && f["event"] === "chat"))["data"], { text: "hi" }, "socket broadcast payload");
      const channels = arr(expectJson(await http.get(`${base}/channels`, { token }), 200, "GET /channels")["channels"], "channels");
      const room = channels.map((c, i) => obj(c, `channels[${i}]`)).find((c) => c["name"] === "room:1");
      equal([room?.["subscribers"], room?.["present"]], [2, 1], "room stats");
      alice.close();
      await bob.next("bob sees alice leave", (f) => f["op"] === "presence" && presenceData(f, "presence").length === 0);
    } finally {
      alice.close();
      bob.close();
    }
  });
}
