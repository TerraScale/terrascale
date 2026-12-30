import { spawn } from "node:child_process";
import fs from "node:fs";
import httpMod from "node:http";
import { arr, equal, num, obj, ok, str, type JsonObject } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, HttpClient } from "../http.ts";
import type { Step } from "../runner.ts";
import { containerAllowlistFile, containerLedgerFile, PLATFORM_OWNER_EMAIL, reservePorts, resolveDotnetRoot, resolveServerBinary, serverFeatures, serverIdentity, serverLimits, startLimitMs } from "../server.ts";
import { createKey, createTenant } from "../tenant.ts";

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
  const patch = (path: string, json: unknown) => http.send("PATCH", `${base}${path}`, { token, json });
  const stats = async (queue: string): Promise<JsonObject> =>
    expectJson(await http.get(`${base}/queues/${queue}`, { token }), 200, `GET /queues/${queue}`);
  const receive = async (queue: string, request: JsonObject, label: string): Promise<Delivery[]> =>
    arr(expectJson(await post(`/queues/${queue}/receive`, request), 200, label)["messages"], `${label}.messages`).map((m, i) => {
      const d = obj(m, `${label}[${i}]`);
      return { id: str(d["id"], `${label}[${i}].id`), lease: str(d["lease"], `${label}[${i}].lease`), attempt: num(d["attempt"], `${label}[${i}].attempt`), body: d["body"] };
    });

  await step("queue: transaction commits enqueue with documents and rolls both back together", async () => {
    expectJson(await post("/collections", { name: "orders", mode: "Schemaless" }), 201, "POST orders");
    const configured = expectJson(await patch("/queues/jobs", { maxAttempts: 3, visibilitySeconds: 30 }), 200, "PATCH jobs");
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
    const browsed = expectJson(await http.get(`${base}/queues/jobs/messages?state=ready&limit=10`, { token }), 200, "browse ready");
    const browsedMsgs = arr(browsed["messages"], "browse ready messages");
    equal(browsedMsgs.length, 1, "browsed ready count");
    const browsedOne = obj(browsedMsgs[0], "browsed[0]");
    equal([browsedOne["id"], browsedOne["state"], browsedOne["attempt"]], [committedId, "ready", 0], "browse does not lease or bump attempt");
    ok(!("lease" in browsedOne), "browse never returns lease token");
    const fetchedOne = expectJson(await http.get(`${base}/queues/jobs/messages/${committedId}`, { token }), 200, "get message");
    equal(fetchedOne["id"], committedId, "get message id");
    ok(!("lease" in fetchedOne), "get message never returns lease token");
    equal(expectJson(await http.get(`${base}/queues/jobs/messages/missing-id`, { token }), 404, "missing message")["code"], "message_not_found", "message_not_found");
    equal(expectJson(await http.get(`${base}/queues/no-such-queue`, { token }), 404, "missing queue")["code"], "queue_not_found", "queue_not_found");
    const [only] = await receive("jobs", { limit: 10 }, "receive jobs");
    equal(only?.id, committedId, "delivered message is the committed one");
    equal(only?.body, { order: "o1" }, "delivered body");
    const afterReceive = await stats("jobs");
    ok(typeof afterReceive["lastReceivedAt"] === "string", "lastReceivedAt set after receive");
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
    const tooFar = await post("/queues/dedup/send", { body: { n: 5 }, delayMs: 7 * 86_400_000 + 1 });
    equal(tooFar.status, 400, "delayMs above 7 days rejected");
    expectJson(await post("/queues/only-delayed/send", { body: { later: true }, delayMs: 60_000 }), 200, "send delayed");
    const delayedStats = await stats("only-delayed");
    equal([delayedStats["ready"], delayedStats["delayed"]], [0, 1], "only-delayed counts");
    ok(!("oldestReadyAt" in delayedStats) || delayedStats["oldestReadyAt"] === null, "delayed message leaves oldestReadyAt empty");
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

  await step("queue: expired lease is lost, retry error shows on dead letter, then replayed and acked", async () => {
    expectJson(await patch("/queues/lease", { maxAttempts: 2, visibilitySeconds: 1 }), 200, "PATCH lease");
    const { id } = expectJson(await post("/queues/lease/send", { body: { task: "x" }, group: "g" }), 200, "send lease");
    expectJson(await post("/queues/lease/send", { body: { task: "y" }, group: "g" }), 200, "send next in group");
    const first = single(await receive("lease", { limit: 2 }, "receive attempt 1"), "attempt 1");
    equal([first.id, first.attempt], [id, 1], "attempt 1");
    const inFlightStats = await stats("lease");
    equal([inFlightStats["inFlight"], inFlightStats["expiredLeases"]], [1, 0], "leased message is inFlight with zero expired leases");
    ok(!("oldestExpiredLeaseAt" in inFlightStats) || inFlightStats["oldestExpiredLeaseAt"] === null, "no oldestExpiredLeaseAt while lease is active");
    const expiryDeadline = Date.now() + 3_000;
    let expiredStats = inFlightStats;
    while (num(expiredStats["expiredLeases"], "expiredLeases") === 0 && Date.now() < expiryDeadline) {
      await new Promise((r) => setTimeout(r, 100));
      expiredStats = await stats("lease");
    }
    equal(expiredStats["expiredLeases"], 1, "expired lease shows in expiredLeases");
    ok(typeof expiredStats["oldestExpiredLeaseAt"] === "string", "oldestExpiredLeaseAt set once lease expires");
    ok(typeof expiredStats["oldestReadyAt"] === "string", "expired lease counts as ready");
    const second = single(await receive("lease", { waitMs: 5_000 }, "receive after lease expiry"), "attempt 2");
    equal([second.id, second.attempt], [id, 2], "attempt 2 after expiry");
    const lost = expectJson(await post("/queues/lease/ack", { id, lease: first.lease }), 409, "ack with expired lease");
    equal(lost["code"], "lease_lost", "lease_lost code");
    const extended = expectJson(await post("/queues/lease/extend", { id, lease: second.lease, visibilitySeconds: 10 }), 200, "extend");
    ok(Date.parse(str(extended["expiresAt"], "extend.expiresAt")) > Date.now() + 5_000, "extend pushes expiresAt");
    const longError = "e".repeat(2500);
    expectJson(await post("/queues/lease/retry", { id, lease: second.lease, error: longError }), 200, "retry final attempt");
    const deadline = Date.now() + 3_000;
    let dead: readonly unknown[] = [];
    while (dead.length === 0 && Date.now() < deadline) {
      dead = arr(expectJson(await http.get(`${base}/queues/lease/messages?state=dead`, { token }), 200, "GET dead")["messages"], "dead.messages");
      if (dead.length === 0) await receive("lease", { waitMs: 200 }, "drain lease");
    }
    equal(dead.map((m, i) => obj(m, `dead[${i}]`)["id"]), [id], "message is dead-lettered");
    const deadItem = obj(dead[0], "dead[0]");
    equal(deadItem["state"], "dead", "dead state");
    equal(deadItem["deadReason"], "max_attempts", "dead reason");
    equal(str(deadItem["lastError"], "dead.lastError").length, 2000, "error truncated to 2000 chars");
    ok(!("lease" in deadItem), "dead browse never returns lease");
    equal((await stats("lease"))["dead"], 1, "dead count");
    const next = single(await receive("lease", {}, "next in group"), "next in group");
    equal(next.body, { task: "y" }, "dead letter unblocks next delivery");
    const replayedRes = expectJson(await post("/queues/lease/replay", { id }), 200, "replay");
    equal(replayedRes, { replayed: 1, notFound: [] }, "replay result");
    equal(await receive("lease", {}, "check active group"), [], "replay respects the active lease in the group");
    expectJson(await post("/queues/lease/ack", { id: next.id, lease: next.lease }), 200, "ack group");
    const replayed = single(await receive("lease", {}, "receive replayed"), "replayed");
    equal([replayed.id, replayed.body], [id, { task: "x" }], "replayed delivery");
    expectJson(await post("/queues/lease/ack", { id, lease: replayed.lease }), 200, "ack replayed");
    const final = await stats("lease");
    equal([final["ready"], final["inFlight"], final["dead"]], [0, 0, 0], "lease queue empty");
  });

  await step("queue: bulk replay, purge preserves in-flight, delete and recreate without old messages", async () => {
    expectJson(await patch("/queues/ops", { maxAttempts: 1, visibilitySeconds: 30 }), 200, "PATCH ops");
    const sent1 = str(expectJson(await post("/queues/ops/send", { body: { k: 1 } }), 200, "send ops 1")["id"], "ops1");
    expectJson(await post("/queues/ops/send", { body: { k: 2 } }), 200, "send ops 2");
    expectJson(await post("/queues/ops/send", { body: { k: 3 } }), 200, "send ops 3");
    const receivedAll = await receive("ops", { limit: 10 }, "receive ops");
    equal(receivedAll.length, 3, "received 3 ops");
    await Promise.all(receivedAll.map(async (d) => expectJson(await post("/queues/ops/retry", { id: d.id, lease: d.lease, error: "boom" }), 200, "kill ops")));
    const byIds = expectJson(await post("/queues/ops/replay", { ids: [sent1, "missing-id"] }), 200, "replay ids");
    equal(byIds, { replayed: 1, notFound: ["missing-id"] }, "bulk replay by ids");
    const byAll = expectJson(await post("/queues/ops/replay", { all: true }), 200, "replay all");
    equal(byAll, { replayed: 2, notFound: [] }, "bulk replay all");
    const inFlight = single(await receive("ops", { limit: 1 }, "lease one ops"), "in-flight ops");
    equal((await http.post(`${base}/queues/ops/purge`, { state: "in_flight" }, { token })).status, 400, "purge rejects in_flight");
    const purgedReady = expectJson(await post("/queues/ops/purge", { state: "ready" }), 200, "purge ready");
    equal(purgedReady, { purged: 2 }, "purged 2 ready messages");
    const opsAfterPurge = await stats("ops");
    equal([opsAfterPurge["ready"], opsAfterPurge["inFlight"]], [0, 1], "in-flight preserved by purge");
    const refusedDelete = expectJson(await http.delete(`${base}/queues/ops`, { token }), 409, "delete non-empty queue");
    equal(refusedDelete["code"], "queue_not_empty", "queue_not_empty code");
    const deleted = expectJson(await http.delete(`${base}/queues/ops?force=true`, { token }), 200, "force delete queue");
    equal([deleted["name"], deleted["deleted"], deleted["deletedMessages"]], ["ops", true, 1], "deleted ops");
    expectJson(await http.get(`${base}/queues/ops`, { token }), 404, "deleted queue is 404");
    const recreated = expectJson(await post("/queues/ops/send", { body: { fresh: true } }), 200, "recreate ops");
    const freshMsg = single(await receive("ops", { limit: 10 }, "receive recreated ops"), "recreated ops");
    equal([freshMsg.id, freshMsg.body], [recreated["id"], { fresh: true }], "recreated queue has only new message");
    equal((await post("/queues/ops/ack", { id: inFlight.id, lease: inFlight.lease })).status, 409, "old lease refused after recreate");
    expectJson(await post("/queues/ops/ack", { id: freshMsg.id, lease: freshMsg.lease }), 200, "ack fresh message");
    equal(expectJson(await http.delete(`${base}/queues/ops`, { token }), 200, "delete empty queue")["deleted"], true, "empty delete");
  });

  await step("queue: batch ack acknowledges valid leases and reports lost leases", async () => {
    const batch = expectJson(await post("/queues/ackbatch/batch", {
      messages: [{ body: { n: 1 } }, { body: { n: 2 } }, { body: { n: 3 } }],
    }), 200, "send ackbatch");
    const ids = arr(batch["messages"], "ackbatch ids").map((m, i) => str(obj(m, `ackbatch[${i}]`)["id"], `ackbatch[${i}].id`));
    const deliveries = await receive("ackbatch", { limit: 10 }, "recv ackbatch");
    equal(deliveries.length, 3, "received 3 ackbatch");
    equal((await post("/queues/ackbatch/ack/batch", { messages: [] })).status, 400, "empty ack batch rejected");
    const settled = expectJson(await post("/queues/ackbatch/ack/batch", {
      messages: [
        { id: deliveries[0]!.id, lease: deliveries[0]!.lease },
        { id: deliveries[1]!.id, lease: "wrong-lease" },
        { id: deliveries[2]!.id, lease: deliveries[2]!.lease },
        { id: "missing-id", lease: "wrong-lease" },
      ],
    }), 200, "ack batch");
    equal(settled["acknowledged"], 2, "ack batch acknowledged count");
    equal(settled["lost"], [deliveries[1]!.id, "missing-id"], "ack batch lost ids");
    const afterOne = await stats("ackbatch");
    equal([afterOne["inFlight"], afterOne["acknowledged"]], [1, 2], "ack batch left lost message in flight");
    const finalAck = expectJson(await post("/queues/ackbatch/ack/batch", {
      messages: [{ id: deliveries[1]!.id, lease: deliveries[1]!.lease }],
    }), 200, "ack batch remaining");
    equal(finalAck, { acknowledged: 1, lost: [] }, "remaining acked");
    const drained = await stats("ackbatch");
    equal([drained["ready"], drained["inFlight"], drained["acknowledged"], ids.length], [0, 0, 3, 3], "ackbatch drained");
  });

  await step("queue: duplicate batch acks and concurrent stats polling keep exact counters", async () => {
    const total = 600;
    for (let start = 0; start < total; start += 200) {
      expectJson(await post("/queues/statrace/batch", {
        messages: Array.from({ length: 200 }, (_, i) => ({ body: { n: start + i } })),
      }), 200, "seed statrace");
    }
    const dupRecv = await receive("statrace", { limit: 20 }, "recv dup ack");
    equal(dupRecv.length, 20, "received 20 for dup check");
    const firstBatch = dupRecv.slice(0, 10).map((d) => ({ id: d.id, lease: d.lease }));
    const intraDup = expectJson(await post("/queues/statrace/ack/batch", {
      messages: [...firstBatch, firstBatch[0]!, firstBatch[1]!],
    }), 200, "intra-batch duplicate ack");
    equal(num(intraDup["acknowledged"], "intraDup.acknowledged"), 10, "intra-batch dup acked once");
    equal(arr(intraDup["lost"], "intraDup.lost"), [firstBatch[0]!.id, firstBatch[1]!.id], "intra-batch dup reported lost");
    const secondBatch = dupRecv.slice(10).map((d) => ({ id: d.id, lease: d.lease }));
    const [resA, resB] = await Promise.all([
      post("/queues/statrace/ack/batch", { messages: secondBatch }),
      post("/queues/statrace/ack/batch", { messages: secondBatch }),
    ]);
    const raceA = expectJson(resA, 200, "concurrent dup ack A");
    const raceB = expectJson(resB, 200, "concurrent dup ack B");
    equal(num(raceA["acknowledged"], "raceA.acked") + num(raceB["acknowledged"], "raceB.acked"), 10, "concurrent dup acks total 10");
    equal(arr(raceA["lost"], "raceA.lost").length + arr(raceB["lost"], "raceB.lost").length, 10, "concurrent dup acks lost 10");

    let polling = true;
    const pollSamples: JsonObject[] = [];
    const poller = (async () => {
      while (polling) {
        const s = await stats("statrace");
        pollSamples.push(s);
        const acked = num(s["acknowledged"], "poll.acknowledged");
        const enq = num(s["enqueued"], "poll.enqueued");
        const balance = enq - acked - num(s["dead"], "poll.dead") - num(s["ready"], "poll.ready") - num(s["delayed"], "poll.delayed") - num(s["inFlight"], "poll.inFlight");
        ok(acked <= total, `acknowledged ${acked} exceeded total ${total}`);
        equal(balance, 0, `stats balance mismatch: ${JSON.stringify(s)}`);
      }
    })();

    let doneCount = 20;
    try {
      await Promise.all(Array.from({ length: 16 }, async (_, worker) => {
        for (;;) {
          if (doneCount >= total) return;
          const msgs = await receive("statrace", { limit: 15, waitMs: 500 }, `statrace w${worker}`);
          if (msgs.length === 0) {
            if (doneCount >= total) return;
            continue;
          }
          const res = expectJson(await post("/queues/statrace/ack/batch", {
            messages: msgs.map((d) => ({ id: d.id, lease: d.lease })),
          }), 200, `statrace ack w${worker}`);
          equal(num(res["acknowledged"], "statrace acked"), msgs.length, "statrace batch fully acked");
          doneCount += msgs.length;
        }
      }));
    } finally {
      polling = false;
      await poller;
    }

    ok(pollSamples.length > 0, "collected concurrent stats polls");
    const finalStats = await stats("statrace");
    equal([finalStats["enqueued"], finalStats["acknowledged"], finalStats["ready"], finalStats["inFlight"], finalStats["dead"], finalStats["delayed"]], [total, total, 0, 0, 0, 0], "statrace exact final stats");
  });

  await step("queue: list pagination and read-only key refused on receive", async () => {
    const readKey = await createKey(http, tenant, "queues-reader", ["db:read"]);
    const firstPage = expectJson(await http.get(`${base}/queues?limit=2`, { token: readKey.secret }), 200, "GET queues limit=2");
    equal(arr(firstPage["queues"], "firstPage.queues").length, 2, "first page has 2 queues");
    const cursor = str(firstPage["nextCursor"], "firstPage.nextCursor");
    const secondPage = expectJson(await http.get(`${base}/queues?limit=2&cursor=${encodeURIComponent(cursor)}`, { token: readKey.secret }), 200, "GET queues page 2");
    ok(arr(secondPage["queues"], "secondPage.queues").length >= 1, "second page has queues");
    const refused = expectJson(await http.post(`${base}/queues/jobs/receive`, { limit: 1 }, { token: readKey.secret }), 403, "read key receive refused");
    equal(refused["code"], "insufficient_scope", "insufficient_scope on receive");
  });

  await step("queue: 64 concurrent receivers and acks drain without duplicates or loss", async () => {
    const total = 256;
    const sentIds: string[] = [];
    for (const [start, count] of [[0, 200], [200, 56]] as const) {
      const batch = expectJson(await post("/queues/conc64/batch", {
        messages: Array.from({ length: count }, (_, i) => ({ body: { n: start + i } })),
      }), 200, "batch conc64");
      for (const [i, m] of arr(batch["messages"], "conc64 ids").entries()) {
        sentIds.push(str(obj(m, `conc64[${i}]`)["id"], `conc64[${i}].id`));
      }
    }
    const seen = new Set<string>();
    const seenNumbers = new Set<number>();
    let claimed = 0;
    await Promise.all(Array.from({ length: 64 }, async (_, worker) => {
      for (;;) {
        if (claimed >= total) return;
        const msgs = await receive("conc64", { limit: 1, waitMs: 2_000 }, `conc64 w${worker}`);
        if (msgs.length === 0) {
          if (claimed >= total) return;
          continue;
        }
        const msg = single(msgs, `conc64 w${worker}`);
        ok(!seen.has(msg.id), `duplicate delivery ${msg.id}`);
        seen.add(msg.id);
        const n = num(obj(msg.body, "conc64 body")["n"], "conc64 body.n");
        ok(!seenNumbers.has(n), `duplicate sequence ${n}`);
        seenNumbers.add(n);
        claimed++;
        expectJson(await post("/queues/conc64/ack", { id: msg.id, lease: msg.lease }), 200, `ack conc64 ${msg.id}`);
      }
    }));
    equal(seen.size, total, "conc64 delivered all unique messages");
    equal([...seen].sort(), [...sentIds].sort(), "conc64 delivered exact sent ids");
    const after = await stats("conc64");
    equal([after["ready"], after["inFlight"], after["acknowledged"]], [0, 0, total], "conc64 drained");
  });

  await step("queue: group order holds under concurrent receivers", async () => {
    const total = 20;
    for (let i = 0; i < total; i++) {
      expectJson(await post("/queues/ordered/send", { body: { n: i }, group: "ord" }), 200, `send ord ${i}`);
    }
    const order: number[] = [];
    let inFlight = 0;
    let maxInFlight = 0;
    await Promise.all(Array.from({ length: 16 }, async (_, worker) => {
      for (;;) {
        if (order.length >= total) return;
        const msgs = await receive("ordered", { limit: 1, waitMs: 1_000 }, `ord w${worker}`);
        if (msgs.length === 0) {
          if (order.length >= total) return;
          continue;
        }
        const msg = single(msgs, `ord w${worker}`);
        inFlight++;
        if (inFlight > maxInFlight) maxInFlight = inFlight;
        order.push(num(obj(msg.body, "ord body")["n"], "ord body.n"));
        await new Promise((r) => setTimeout(r, 5));
        inFlight--;
        expectJson(await post("/queues/ordered/ack", { id: msg.id, lease: msg.lease }), 200, `ack ord ${msg.id}`);
      }
    }));
    equal(maxInFlight, 1, "at most one message in flight per group");
    equal(order, Array.from({ length: total }, (_, i) => i), "group delivered in strict order");
    const after = await stats("ordered");
    equal([after["ready"], after["inFlight"], after["acknowledged"]], [0, 0, total], "ordered drained");
  });

  await step("queue: SIGKILL between receive and ack redelivers after lease expiry", async () => {
    const binary = resolveServerBinary();
    const dotnetRoot = resolveDotnetRoot();
    const reservation = await reservePorts(1);
    const port = reservation.ports[0]!;
    const tmpDir = fs.mkdtempSync("/tmp/ts-qkill-");
    const dataDir = `${tmpDir}/data`;
    const s3Dir = `${tmpDir}/s3`;
    const mailDir = `${tmpDir}/mail`;
    fs.mkdirSync(dataDir, { recursive: true });
    fs.mkdirSync(s3Dir, { recursive: true });
    fs.mkdirSync(mailDir, { recursive: true });
    fs.writeFileSync(`${dataDir}/app-routes.json`, "[]");
    fs.writeFileSync(containerAllowlistFile(dataDir), JSON.stringify({ services: [] }));
    const baseUrl = `http://127.0.0.1:${port}`;
    const env: NodeJS.ProcessEnv = {
      PATH: process.env["PATH"],
      HOME: process.env["HOME"],
      TS_PORT: String(port),
      TS_DATA_DIR: dataDir,
      TS_PUBLIC_URL: baseUrl,
      TS_LOCAL_DEV: "true",
      TS_APPS_DOMAIN: "localhost",
      TS_APP_ROUTES_FILE: `${dataDir}/app-routes.json`,
      TS_CONTAINERS_ALLOWLIST: containerAllowlistFile(dataDir),
      TS_CONTAINERS_LEDGER: containerLedgerFile(dataDir),
      TS_REGION: serverIdentity.region,
      TS_NODE: serverIdentity.node,
      TS_AUTH_RATE_LIMIT_PER_MINUTE: String(serverLimits.authRateLimitPerMinute),
      TS_MAX_OBJECT_BYTES: String(serverLimits.maxObjectBytes),
      TS_STRIPE_WEBHOOK_SECRET: serverLimits.stripeWebhookSecret,
      TS_STRIPE_PRICE_HOBBY: serverLimits.stripeHobbyPriceId,
      TS_STRIPE_PRICE_PRO: serverLimits.stripeProPriceId,
      TS_STRIPE_PRICE_ENTERPRISE: serverLimits.stripeEnterprisePriceId,
      TS_S3_LOCAL_DIR: s3Dir,
      TS_SMTP_CAPTURE_DIR: mailDir,
      TS_PLATFORM_OWNER_EMAIL: PLATFORM_OWNER_EMAIL,
      TS_TIERED_ENABLED: serverFeatures.tieredEnabled,
      DOTNET_NOLOGO: "1",
    };
    if (dotnetRoot !== undefined) env["DOTNET_ROOT"] = dotnetRoot;
    const waitReady = async (): Promise<void> => {
      const deadline = Date.now() + startLimitMs;
      for (;;) {
        try {
          const r = await fetch(`${baseUrl}/ready`, { signal: AbortSignal.timeout(1_000) });
          if (r.status === 200) return;
        } catch {
        }
        if (Date.now() > deadline) throw new Error("kill-test server did not become ready");
        await new Promise((r) => setTimeout(r, 100));
      }
    };
    const startServer = () => spawn(binary, [], { cwd: dataDir, env, stdio: "ignore" });
    let child = startServer();
    try {
      await waitReady();
      const client = new HttpClient(baseUrl);
      const t = await createTenant(client, "qkill", "kdb");
      expectJson(await client.send("PATCH", "/databases/kdb/queues/crash", { token: t.key, json: { maxAttempts: 3, visibilitySeconds: 1 } }), 200, "PATCH crash");
      const sentId = str(expectJson(await client.post("/databases/kdb/queues/crash/send", { body: { survive: true } }, { token: t.key }), 200, "send crash")["id"], "crash.id");
      const firstBatch = arr(expectJson(await client.post("/databases/kdb/queues/crash/receive", { limit: 1 }, { token: t.key }), 200, "recv crash 1")["messages"], "crash1.messages");
      equal(firstBatch.length, 1, "first delivery before SIGKILL");
      const firstMsg = obj(firstBatch[0], "crash1[0]");
      equal([firstMsg["id"], firstMsg["attempt"]], [sentId, 1], "crash attempt 1");
      child.kill("SIGKILL");
      await new Promise((resolve) => child.once("exit", resolve));
      child = startServer();
      await waitReady();
      const secondBatch = arr(expectJson(await client.post("/databases/kdb/queues/crash/receive", { limit: 1, waitMs: 5_000 }, { token: t.key }), 200, "recv crash 2")["messages"], "crash2.messages");
      equal(secondBatch.length, 1, "redelivered after SIGKILL and lease expiry");
      const secondMsg = obj(secondBatch[0], "crash2[0]");
      equal([secondMsg["id"], secondMsg["attempt"], secondMsg["body"]], [sentId, 2, { survive: true }], "crash attempt 2");
      expectJson(await client.post("/databases/kdb/queues/crash/ack", { id: sentId, lease: str(secondMsg["lease"], "crash2.lease") }, { token: t.key }), 200, "ack crash");
      const after = expectJson(await client.get("/databases/kdb/queues/crash", { token: t.key }), 200, "stats crash");
      equal([after["ready"], after["inFlight"], after["acknowledged"]], [0, 0, 1], "crash drained");
    } finally {
      if (child.exitCode === null && child.signalCode === null) {
        child.kill("SIGTERM");
        await new Promise((resolve) => child.once("exit", resolve));
      }
      await reservation.release();
      fs.rmSync(tmpDir, { recursive: true, force: true });
    }
  });

  await step("queue: metrics overview, series, errors and tenant key isolation", async () => {
    const readKey = await createKey(http, tenant, "queues-metrics-reader", ["db:read"]);
    expectJson(await patch("/queues/metricsq", { maxAttempts: 1, visibilitySeconds: 30 }), 200, "PATCH metricsq");
    expectJson(await post("/queues/metricsq/send", { body: { idx: 1 } }), 200, "send metricsq 1");
    expectJson(await post("/queues/metricsq/send", { body: { idx: 2 } }), 200, "send metricsq 2");
    expectJson(await post("/queues/metricsq/send", { body: { idx: 3 } }), 200, "send metricsq 3");
    const deliveries = await receive("metricsq", { limit: 10 }, "receive metricsq");
    equal(deliveries.length, 3, "received 3 metricsq");
    expectJson(await post("/queues/metricsq/ack", { id: deliveries[0]!.id, lease: deliveries[0]!.lease }), 200, "ack metricsq 1");
    expectJson(await post("/queues/metricsq/retry", { id: deliveries[1]!.id, lease: deliveries[1]!.lease, error: "SMTP timeout to 10.0.0.1:587 after 3000ms" }), 200, "fail metricsq 2");
    expectJson(await post("/queues/metricsq/retry", { id: deliveries[2]!.id, lease: deliveries[2]!.lease, error: "SMTP timeout to 10.0.0.2:587 after 4500ms" }), 200, "fail metricsq 3");
    const overview = expectJson(await http.get("/queues?sort=problems", { token: readKey.secret }), 200, "GET /queues");
    const entries = arr(overview["queues"], "overview.queues").map((q, i) => obj(q, `overview.queues[${i}]`));
    const found = entries.find((q) => q["database"] === "qdb" && q["name"] === "metricsq");
    ok(found !== undefined, "metricsq appears in project queue overview");
    ok(num(found?.["sent24h"], "metricsq.sent24h") >= 3, "metricsq sent24h >= 3");
    ok(num(found?.["acknowledged24h"], "metricsq.acknowledged24h") >= 1, "metricsq acknowledged24h >= 1");
    ok(num(found?.["deadLettered24h"], "metricsq.deadLettered24h") >= 2, "metricsq deadLettered24h >= 2");
    const hourly = arr(found?.["sentHourly24h"], "metricsq.sentHourly24h");
    equal(hourly.length, 24, "metricsq sentHourly24h has 24 buckets");
    ok(num(hourly[23], "metricsq.sentHourly24h[23]") >= 3, "latest hour bucket has >= 3 sent");
    const projMetrics = expectJson(await http.get("/queue-metrics?range=1h", { token: readKey.secret }), 200, "GET /queue-metrics");
    const projTotals = obj(projMetrics["totals"], "projMetrics.totals");
    ok(num(projTotals["sent"], "projTotals.sent") >= 3, "projTotals.sent >= 3");
    ok(arr(projMetrics["series"], "projMetrics.series").length >= 1, "projMetrics.series non-empty");
    ok(arr(projMetrics["topByVolume"], "projMetrics.topByVolume").length >= 1, "topByVolume non-empty");
    const qMetrics = expectJson(await http.get(`${base}/queues/metricsq/metrics?range=1h`, { token: readKey.secret }), 200, "GET queue metrics");
    const qTotals = obj(qMetrics["totals"], "qMetrics.totals");
    equal(num(qTotals["sent"], "qTotals.sent"), 3, "metricsq sent");
    equal(num(qTotals["received"], "qTotals.received"), 3, "metricsq received");
    equal(num(qTotals["acknowledged"], "qTotals.acknowledged"), 1, "metricsq acknowledged");
    equal(num(qTotals["deadLettered"], "qTotals.deadLettered"), 2, "metricsq deadLettered");
    ok(num(qTotals["bytesSent"], "qTotals.bytesSent") > 0, "metricsq bytesSent > 0");
    ok(arr(qMetrics["series"], "qMetrics.series").length >= 1, "qMetrics.series non-empty");
    const errors = expectJson(await http.get(`${base}/queues/metricsq/errors`, { token: readKey.secret }), 200, "GET queue errors");
    equal(num(errors["scanned"], "errors.scanned"), 2, "errors scanned 2");
    const groups = arr(errors["groups"], "errors.groups").map((g, i) => obj(g, `errors.groups[${i}]`));
    equal(groups.length, 1, "equal errors collapsed into one group");
    equal(num(groups[0]?.["count"], "errors.groups[0].count"), 2, "error group count 2");
    ok(str(groups[0]?.["exampleError"], "errors.groups[0].exampleError").includes("SMTP timeout"), "exampleError carries live message text");
    const otherTenant = await createTenant(http, "queues_other", "qdb");
    const otherKey = await createKey(http, otherTenant, "queues-other-reader", ["db:read"]);
    const otherOverview = expectJson(await http.get("/queues", { token: otherKey.secret }), 200, "GET /queues as other tenant");
    const otherEntries = arr(otherOverview["queues"], "otherOverview.queues").map((q, i) => obj(q, `otherOverview.queues[${i}]`));
    ok(!otherEntries.some((q) => q["name"] === "metricsq"), "other tenant cannot see metricsq");
    const otherQ = await http.get(`/projects/${tenant.projectId}/databases/qdb/queues/metricsq/metrics?range=1h`, { token: otherKey.secret });
    equal(otherQ.status, 403, "other tenant refused cross-project queue metrics");
    const otherErr = await http.get(`/projects/${tenant.projectId}/databases/qdb/queues/metricsq/errors`, { token: otherKey.secret });
    equal(otherErr.status, 403, "other tenant refused cross-project queue errors");
  });

  await step("queue: purge and replay all while messages are being sent", async () => {
    for (let i = 0; i < 4; i++) {
      expectJson(await post("/queues/purgerace/batch", {
        messages: Array.from({ length: 250 }, (_, j) => ({ body: { old: i * 250 + j } })),
      }), 200, `seed purgerace ${i}`);
    }
    const [purgeRes, ...sendRes] = await Promise.all([
      post("/queues/purgerace/purge", { state: "ready" }),
      ...Array.from({ length: 4 }, (_, k) =>
        post("/queues/purgerace/batch", { messages: Array.from({ length: 50 }, (_, i) => ({ body: { fresh: k * 50 + i } })) })
      ),
    ]);
    const purged = num(expectJson(purgeRes, 200, "concurrent purge")["purged"], "purged");
    for (const sr of sendRes) expectJson(sr, 200, "concurrent send");
    const afterPurge = await stats("purgerace");
    equal(purged + num(afterPurge["ready"], "ready after purge"), num(afterPurge["enqueued"], "enqueued"), "purge+ready=enqueued");
    equal(num(afterPurge["enqueued"], "enqueued total"), 1200, "exact enqueued count");

    expectJson(await patch("/queues/replayrace", { maxAttempts: 1, visibilitySeconds: 30 }), 200, "PATCH replayrace");
    for (let i = 0; i < 2; i++) {
      expectJson(await post("/queues/replayrace/batch", {
        messages: Array.from({ length: 250 }, (_, j) => ({ body: { d: i * 250 + j } })),
      }), 200, `seed replayrace ${i}`);
    }
    for (let i = 0; i < 5; i++) {
      const batch = await receive("replayrace", { limit: 100 }, `recv replayrace ${i}`);
      await Promise.all(batch.map(async (m) => expectJson(await post("/queues/replayrace/retry", { id: m.id, lease: m.lease, error: "dead" }), 200, "kill")));
    }
    const [replayRes, ...replaySendRes] = await Promise.all([
      post("/queues/replayrace/replay", { all: true }),
      ...Array.from({ length: 3 }, (_, k) =>
        post("/queues/replayrace/batch", { messages: Array.from({ length: 25 }, (_, i) => ({ body: { nf: k * 25 + i } })) })
      ),
    ]);
    const replayed = num(expectJson(replayRes, 200, "concurrent replay all")["replayed"], "replayed");
    for (const sr of replaySendRes) expectJson(sr, 200, "concurrent replay send");
    const afterReplay = await stats("replayrace");
    equal(replayed, 500, "all 500 dead replayed");
    equal([num(afterReplay["dead"], "dead"), num(afterReplay["ready"], "ready"), num(afterReplay["enqueued"], "enqueued")], [0, 575, 575], "replayrace exact counts");
  });

  await step("queue: 1000 waiting receivers wake only one on a single message", async () => {
    const parsedUrl = new URL(http.baseUrl);
    const agent = new httpMod.Agent({ keepAlive: false, maxSockets: Infinity });
    const rawPost = (p: string, body: string) =>
      new Promise<{ status: number; body: string }>((resolve, reject) => {
        const req = httpMod.request({
          hostname: parsedUrl.hostname,
          port: Number(parsedUrl.port),
          path: `${base}${p}`,
          method: "POST",
          agent,
          headers: { authorization: `Bearer ${token}`, "content-type": "application/json", "content-length": Buffer.byteLength(body) },
        }, (res) => {
          const chunks: Buffer[] = [];
          res.on("data", (c: Buffer) => chunks.push(c));
          res.on("end", () => resolve({ status: res.statusCode ?? 0, body: Buffer.concat(chunks).toString("utf8") }));
        });
        req.on("error", reject);
        req.write(body);
        req.end();
      });

    const t0 = Date.now();
    const waitBody = JSON.stringify({ limit: 1, waitMs: 4_000 });
    const waiters = Array.from({ length: 1_000 }, () =>
      rawPost("/queues/wake1k/receive", waitBody).then((r) => ({
        status: r.status,
        count: arr(obj(JSON.parse(r.body), "wake resp")["messages"], "wake.messages").length,
      }))
    );
    await new Promise((r) => setTimeout(r, 800));
    const sent = await rawPost("/queues/wake1k/send", JSON.stringify({ body: { one: true } }));
    equal(sent.status, 200, "wake1k send status");
    const outcomes = await Promise.all(waiters);
    const elapsed = Date.now() - t0;
    const gotCount = outcomes.filter((o) => o.count === 1).length;
    equal(gotCount, 1, "exactly one waiting receiver got the message");
    ok(outcomes.every((o) => o.status === 200), "all 1000 waiting receivers returned 200");
    ok(elapsed < 6_500, `1000 waiters exceeded budget: ${elapsed}ms`);
    agent.destroy();
  });

  await step("queue: implicit dead excludes oldestReadyAt and delete wakes waiting receivers", async () => {
    expectJson(await patch("/queues/impdead", { maxAttempts: 1, visibilitySeconds: 1 }), 200, "PATCH impdead");
    expectJson(await post("/queues/impdead/send", { body: { old: true } }), 200, "send impdead old");
    single(await receive("impdead", { limit: 1 }, "lease impdead"), "impdead lease");
    await new Promise((r) => setTimeout(r, 1_300));
    const deadOnly = await stats("impdead");
    equal([deadOnly["ready"], deadOnly["dead"]], [0, 1], "implicit dead counts");
    ok(!("oldestReadyAt" in deadOnly) || deadOnly["oldestReadyAt"] === null, "implicit dead leaves oldestReadyAt empty");
    const freshAt = Date.now();
    expectJson(await post("/queues/impdead/send", { body: { fresh: true } }), 200, "send impdead fresh");
    expectJson(await post("/queues/impdead/send", { body: { later: true }, delayMs: 60_000 }), 200, "send impdead delayed");
    const mixed = await stats("impdead");
    equal([mixed["ready"], mixed["delayed"], mixed["dead"]], [1, 1, 1], "mixed implicit dead counts");
    ok(Date.parse(str(mixed["oldestReadyAt"], "mixed.oldestReadyAt")) >= freshAt - 500, "oldestReadyAt points to fresh message");
    expectJson(await http.delete(`${base}/queues/impdead?force=true`, { token }), 200, "delete impdead");

    const waiter = post("/queues/waitdel/receive", { limit: 1, waitMs: 5_000 });
    await new Promise((r) => setTimeout(r, 200));
    expectJson(await patch("/queues/waitdel", { maxAttempts: 3, visibilitySeconds: 30 }), 200, "create waitdel");
    const delStarted = Date.now();
    expectJson(await http.delete(`${base}/queues/waitdel?force=true`, { token }), 200, "delete waitdel");
    equal(arr(expectJson(await waiter, 200, "waitdel waiter")["messages"], "waitdel.messages").length, 0, "waitdel returned empty");
    ok(Date.now() - delStarted < 1_500, "delete woke waiting receiver immediately");
  });

  await step("channels: enabled by default and return 200/400 on routes", async () => {
    equal((await http.get(`${base}/channels`, { token })).status, 200, "GET /channels when enabled by default");
    equal((await http.post(`${base}/channels/room:1/broadcast`, { event: "ping", data: { n: 1 } }, { token })).status, 200, "POST /channels/room:1/broadcast when enabled by default");
    equal((await http.get(`${base}/channels/socket`, { token })).status, 400, "GET /channels/socket without upgrade when enabled by default");
    const projectChannels = await http.get(`/projects/${encodeURIComponent(tenant.projectId)}/channels`, { token });
    equal(projectChannels.status, 200, "GET /projects/{projectId}/channels");
  });

  await step("channels: TS_CHANNELS_ENABLED=false emergency switch returns 404 on all routes", async () => {
    const binary = resolveServerBinary();
    const dotnetRoot = resolveDotnetRoot();
    const reservation = await reservePorts(1);
    const port = reservation.ports[0]!;
    const tmpDir = fs.mkdtempSync("/tmp/ts-channels-off-");
    const dataDir = `${tmpDir}/data`;
    const s3Dir = `${tmpDir}/s3`;
    const mailDir = `${tmpDir}/mail`;
    fs.mkdirSync(dataDir, { recursive: true });
    fs.mkdirSync(s3Dir, { recursive: true });
    fs.mkdirSync(mailDir, { recursive: true });
    fs.writeFileSync(`${dataDir}/app-routes.json`, "[]");
    fs.writeFileSync(containerAllowlistFile(dataDir), JSON.stringify({ services: [] }));
    const baseUrl = `http://127.0.0.1:${port}`;
    const env: NodeJS.ProcessEnv = {
      PATH: process.env["PATH"],
      HOME: process.env["HOME"],
      TS_PORT: String(port),
      TS_DATA_DIR: dataDir,
      TS_PUBLIC_URL: baseUrl,
      TS_LOCAL_DEV: "true",
      TS_APPS_DOMAIN: "localhost",
      TS_APP_ROUTES_FILE: `${dataDir}/app-routes.json`,
      TS_CONTAINERS_ALLOWLIST: containerAllowlistFile(dataDir),
      TS_CONTAINERS_LEDGER: containerLedgerFile(dataDir),
      TS_REGION: serverIdentity.region,
      TS_NODE: serverIdentity.node,
      TS_AUTH_RATE_LIMIT_PER_MINUTE: String(serverLimits.authRateLimitPerMinute),
      TS_MAX_OBJECT_BYTES: String(serverLimits.maxObjectBytes),
      TS_STRIPE_WEBHOOK_SECRET: serverLimits.stripeWebhookSecret,
      TS_STRIPE_PRICE_HOBBY: serverLimits.stripeHobbyPriceId,
      TS_STRIPE_PRICE_PRO: serverLimits.stripeProPriceId,
      TS_STRIPE_PRICE_ENTERPRISE: serverLimits.stripeEnterprisePriceId,
      TS_S3_LOCAL_DIR: s3Dir,
      TS_SMTP_CAPTURE_DIR: mailDir,
      TS_PLATFORM_OWNER_EMAIL: PLATFORM_OWNER_EMAIL,
      TS_TIERED_ENABLED: serverFeatures.tieredEnabled,
      TS_CHANNELS_ENABLED: "false",
      DOTNET_NOLOGO: "1",
    };
    if (dotnetRoot !== undefined) env["DOTNET_ROOT"] = dotnetRoot;
    const child = spawn(binary, [], { cwd: dataDir, env, stdio: "ignore" });
    try {
      const deadline = Date.now() + startLimitMs;
      for (;;) {
        try {
          const r = await fetch(`${baseUrl}/ready`, { signal: AbortSignal.timeout(1_000) });
          if (r.status === 200) break;
        } catch {
        }
        if (Date.now() > deadline) throw new Error("channels-off server did not become ready");
        await new Promise((r) => setTimeout(r, 100));
      }
      const offHttp = new HttpClient(baseUrl);
      const offTenant = await createTenant(offHttp, "channels_off", "cdb");
      const offToken = offTenant.key;
      const offBase = "/databases/cdb";
      equal((await offHttp.get(`${offBase}/channels`, { token: offToken })).status, 404, "GET /channels when disabled");
      equal((await offHttp.post(`${offBase}/channels/room:1/broadcast`, { event: "ping", data: { n: 1 } }, { token: offToken })).status, 404, "POST /channels/room:1/broadcast when disabled");
      equal((await offHttp.get(`${offBase}/channels/socket`, { token: offToken })).status, 404, "GET /channels/socket when disabled");
      const parsedUrl = new URL(offHttp.baseUrl);
      const upgradeStatus = await new Promise<number>((resolve, reject) => {
        const req = httpMod.request({
          hostname: parsedUrl.hostname,
          port: Number(parsedUrl.port),
          path: `${offBase}/channels/socket`,
          method: "GET",
          headers: {
            authorization: `Bearer ${offToken}`,
            connection: "Upgrade",
            upgrade: "websocket",
            "sec-websocket-version": "13",
            "sec-websocket-key": "dGhlIHNhbXBsZSBub25jZQ==",
          },
        });
        req.on("response", (res) => {
          res.resume();
          resolve(res.statusCode ?? 0);
        });
        req.on("upgrade", (_res, socket) => {
          socket.destroy();
          reject(new Error("WebSocket upgrade was accepted while channels are disabled"));
        });
        req.on("error", reject);
        req.end();
      });
      equal(upgradeStatus, 404, "WS upgrade /channels/socket when disabled");
    } finally {
      if (child.exitCode === null && child.signalCode === null) {
        child.kill("SIGTERM");
        await new Promise((resolve) => child.once("exit", resolve));
      }
      await reservation.release();
      fs.rmSync(tmpDir, { recursive: true, force: true });
    }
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
      expectJson(await http.post(`${base}/channels/room:1/broadcast`, { event: "ping", data: { n: 1 } }, { token }), 200, "HTTP broadcast");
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
