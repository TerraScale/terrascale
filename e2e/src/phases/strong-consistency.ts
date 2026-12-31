import fs from "node:fs";
import { arr, equal, obj, ok, str } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, type HttpClient, type HttpResponse } from "../http.ts";
import type { Step } from "../runner.ts";
import { startLimitMs } from "../server.ts";
import { delay, startStrongCluster, type StrongCluster, waitFor } from "../strong-cluster.ts";

const base = "/databases/ledger";
const code = (res: HttpResponse): string => {
  const body = res.body as { error?: { code?: string }; code?: string } | undefined;
  return body?.error?.code ?? body?.code ?? "";
};

class Ledger {
  readonly cluster: StrongCluster;
  readonly token: string;
  readonly acked = new Map<string, number>();
  races = 0;
  undecided = 0;
  unavailable = 0;

  constructor(cluster: StrongCluster) {
    this.cluster = cluster;
    this.token = cluster.tenant.key;
  }

  alive(): HttpClient[] {
    return this.cluster.clients.filter((_, i) => this.cluster.nodes[i]!.pid !== undefined);
  }

  async call(client: HttpClient, method: string, path: string, json?: unknown, headers?: Record<string, string>): Promise<HttpResponse | undefined> {
    const res = await client.send(method, `${base}${path}`, { token: this.token, ...(json === undefined ? {} : { json }), ...(headers === undefined ? {} : { headers }), timeoutMs: 20_000 }).catch(() => undefined);
    if (res === undefined || code(res) === "strong_outcome_unknown") {
      this.undecided++;
      return undefined;
    }
    if (res.status === 503) {
      ok((path.startsWith("/queues/") && code(res) === "queue_owner_unavailable") || ["strong_owner_unavailable", "region_unavailable", "replication_catching_up", "replication_unavailable", "storage_busy"].includes(code(res)), `unexpected 503 ${res.text}`);
      this.unavailable++;
    }
    return res;
  }

  async read(path: string, timeoutMs = 40_000): Promise<Record<string, unknown>> {
    return waitFor(`read ${path}`, timeoutMs, async () => {
      for (const client of this.alive()) {
        const res = await this.call(client, "GET", path);
        if (res?.status === 200) return obj(res.body, path);
      }
      throw new Error("no server answered");
    });
  }

  async write(path: string, json: unknown, method = "POST", timeoutMs = 40_000): Promise<Record<string, unknown>> {
    return waitFor(`write ${path}`, timeoutMs, async () => {
      for (const client of this.alive()) {
        const res = await this.call(client, method, path, json);
        if (res !== undefined && res.status < 300) return obj(res.body, path);
        if (res !== undefined && res.status !== 503) throw new Error(`${res.status} ${res.text}`);
      }
      throw new Error("no server accepted it");
    });
  }

  async race(id: string, disturb?: () => Promise<unknown>): Promise<void> {
    const round = ++this.races;
    const before = await this.read(`/collections/stock/documents/${id}`);
    const old = obj(before["data"], "data")["winner"];
    const contenders = [...this.alive(), ...this.alive()];
    const attempts = contenders.map((client, i) => this.call(client, "PATCH", `/collections/stock/documents/${id}`, { winner: `race-${round}-${i}` }, { "If-Match": `"${str(before["updatedAt"], "updatedAt")}"` }));
    const [results] = await Promise.all([Promise.all(attempts), disturb?.()]);
    for (const res of results) ok(res === undefined || [200, 412, 503].includes(res.status), `race answered ${res?.status} ${res?.text}`);
    const winners = results.flatMap((res, i) => (res?.status === 200 ? [`race-${round}-${i}`] : []));
    const possible = results.flatMap((res, i) => (res === undefined ? [`race-${round}-${i}`] : []));
    ok(winners.length <= 1, `If-Match race had ${winners.length} winners`);
    if (disturb === undefined) equal(winners.length, 1, "exactly one winner");
    const after = obj((await this.read(`/collections/stock/documents/${id}`))["data"], "data")["winner"];
    if (winners.length === 1) equal(after, winners[0], "the acknowledged winner is what later reads show");
    else ok(after === old || possible.includes(String(after)), `a refused write appeared: ${String(after)}`);
  }

  async allocate(worker: number, until: () => boolean): Promise<void> {
    while (!until()) {
      const clients = this.alive();
      if (clients.length === 0) return;
      const client = clients[worker % clients.length]!;
      const counter = await this.call(client, "GET", "/collections/counters/documents/fiscal");
      if (counter?.status !== 200) {
        await delay(100);
        continue;
      }
      const doc = obj(counter.body, "counter");
      const next = Number(obj(doc["data"], "data")["next"]);
      const res = await this.call(client, "POST", "/transactions", {
        operations: [
          { op: "Update", collection: "counters", id: "fiscal", data: { next: next + 1 }, ifUpdatedAt: doc["updatedAt"] },
          { op: "Create", collection: "documents", id: `doc-${next}`, data: { number: next, worker } },
          { op: "Enqueue", collection: "issued", data: { body: { number: next } } },
        ],
      });
      if (res?.status === 200) {
        ok(!this.acked.has(`doc-${next}`), `number ${next} was acknowledged twice`);
        this.acked.set(`doc-${next}`, worker);
      } else if (res !== undefined) {
        ok([409, 412, 503].includes(res.status), `allocation answered ${res.status} ${res.text}`);
      }
      await delay(5);
    }
  }

  async verify(label: string): Promise<number> {
    const numbers = new Map<string, number>();
    let cursor = "";
    do {
      const page = await this.read(`/collections/documents/documents?limit=200&offset=${numbers.size}`);
      const items = arr(page["items"], "items");
      for (const item of items) {
        const doc = obj(item, "doc");
        numbers.set(str(doc["id"], "id"), Number(obj(doc["data"], "data")["worker"]));
      }
      cursor = items.length === 200 ? "more" : "";
    } while (cursor !== "");
    for (const [id, worker] of this.acked) equal(numbers.get(id), worker, `${label}: acknowledged ${id}`);
    const next = Number(obj((await this.read("/collections/counters/documents/fiscal"))["data"], "data")["next"]);
    equal(numbers.size, next - 1, `${label}: numbers have no gap`);
    for (let n = 1; n < next; n++) ok(numbers.has(`doc-${n}`), `${label}: number ${n} is missing`);
    return numbers.size;
  }
}

export async function strongConsistencyPhase(ctx: Context, step: Step): Promise<void> {
  const cluster = await startStrongCluster(["gru", "gru", "sjc"], undefined, { TS_S3_LOCAL_DIR: `${ctx.s3Dir}/strong-cluster`, TS_TIERED_ENABLED: "true" });
  const { nodes, clients, tenant } = cluster;
  const ledger = new Ledger(cluster);
  const token = tenant.key;
  const index = (name: string): number => nodes.findIndex((n) => n.spec.name === name);
  try {
    await step("strong: a database can have it from its creation, in one region or in several", async () => {
      for (const [name, regions, consistency] of [["lonely", ["sjc"], "strong"], ["thin", ["gru", "sjc"], "regional"]] as const) {
        expectJson(await clients[0]!.post("/databases", { name, regions, consistency }, { token }), 201, `create ${name}`);
        for (const c of [clients[0]!, clients[2]!]) await waitFor(`${name} takes a write`, 30_000, async () => {
          const res = await c.post(`/databases/${name}/collections/notes/documents`, { text: "a" }, { token });
          if (res.status !== 201 && res.status !== 404) throw new Error(`${res.status} ${res.text}`);
          if (res.status === 404) await c.post(`/databases/${name}/collections`, { name: "notes", mode: "Schemaless" }, { token });
          if (res.status === 404) throw new Error("collection first");
        });
      }
      equal((await clients[0]!.post("/databases", { name: "odd", consistency: "linearizable" }, { token })).status, 400, "unknown mode");
      const created = expectJson(await clients[0]!.post("/databases", { name: "ledger", regions: ["gru", "sjc"], consistency: "strong" }, { token }), 201, "create ledger");
      equal(created["consistency"], "strong", "consistency is reported");
      equal(expectJson(await clients[0]!.get("/databases/plain", { token }), 200, "plain")["consistency"] ?? "eventual", "eventual", "the default stays eventual");
      for (const [name, fields] of [
        ["stock", [{ name: "winner", type: "Text" }]],
        ["slots", [{ name: "slot", type: "Text", required: true, unique: true }]],
        ["counters", [{ name: "next", type: "Whole", required: true }]],
        ["documents", [{ name: "number", type: "Whole", required: true, unique: true }, { name: "worker", type: "Whole" }]],
      ] as const) {
        await ledger.write("/collections", { name, mode: "Schema", fields });
      }
      await ledger.write("/collections/counters/documents", { id: "fiscal", next: 1 });
      for (let i = 0; i < 4; i++) await ledger.write("/collections/stock/documents", { id: `item-${i}`, winner: "none" });
      const owner = clients[index(await cluster.ownerOf("ledger"))]!;
      const eviction = await owner.post(`/projects/${tenant.projectId}/databases/ledger/evict`, {}, { token });
      equal([eviction.status, code(eviction), eviction.text.includes("strong or regional consistency")], [409, "eviction_conflict", true], "replication keeps its local copy after writes");
    });

    await step("strong: concurrent If-Match, unique values and ids sent to different servers give one winner", async () => {
      for (let round = 0; round < 25; round++) {
        await ledger.race(`item-${round % 4}`);
        const unique = await Promise.all(clients.map((c) => ledger.call(c, "POST", "/collections/slots/documents", { slot: `s-${round}` })));
        equal(unique.map((r) => r?.status).sort().join(","), "201,409,409", "one unique value wins");
        const ids = await Promise.all(clients.map((c, i) => ledger.call(c, "POST", "/collections/slots/documents", { id: `id-${round}`, slot: `i-${round}-${i}` })));
        equal(ids.map((r) => r?.status).sort().join(","), "201,409,409", "one create with the id wins");
      }
      equal(ledger.undecided + ledger.unavailable, 0, "a healthy cluster answers every request");
    });

    await step("strong: a committed write is read on every server at once, and a failed transaction sends nothing", async () => {
      for (let i = 0; i < 20; i++) {
        expectJson(await clients[i % 3]!.send("PATCH", `${base}/collections/stock/documents/item-0`, { token, json: { winner: `r-${i}` } }), 200, "patch");
        const seen = await Promise.all(clients.map((c) => c.get(`${base}/collections/stock/documents/item-0`, { token })));
        for (const res of seen) {
          equal(obj(expectJson(res, 200, "read")["data"], "data")["winner"], `r-${i}`, "read after commit");
          ok((res.headers.get("cache-control") ?? "").includes("no-store"), "strong reads are never cached");
        }
      }
      const failed = await clients[1]!.post(`${base}/transactions`, { operations: [
        { op: "Enqueue", collection: "issued", data: { body: { number: -1 } } },
        { op: "Create", collection: "slots", data: { slot: "s-0" } },
      ] }, { token });
      equal(failed.status, 409, "the transaction fails on the taken slot");
      equal(arr(expectJson(await clients[2]!.post(`${base}/queues/issued/receive`, { limit: 10 }, { token }), 200, "receive")["messages"], "messages").length, 0, "no message was sent");
      await ledger.write("/queues/billed/send", { body: { n: 1 } });
      const message = obj(arr(expectJson(await clients[0]!.post(`${base}/queues/billed/receive`, { limit: 1, visibilitySeconds: 120 }, { token }), 200, "receive")["messages"], "messages")[0], "message");
      const settle = (c: HttpClient, slot: string): Promise<HttpResponse> => c.post(`${base}/transactions`, { operations: [
        { op: "Create", collection: "slots", data: { slot } }, { op: "Ack", collection: "billed", id: String(message["id"]), data: { lease: message["lease"] } },
      ] }, { token });
      equal((await settle(clients[2]!, "s-0")).status, 409, "a failed transaction acknowledges nothing");
      expectJson(await settle(clients[2]!, "billed-1"), 200, "acknowledge with a document");
      ok((await settle(clients[1]!, "billed-2")).status >= 400, "a message is acknowledged once");
      equal(JSON.stringify(expectJson(await clients[1]!.post(`${base}/collections/slots/query`, { where: { op: "StartsWith", field: "slot", value: "billed-" }, limit: 10 }, { token }), 200, "slots")["items"]).match(/billed-\d/g)?.join(","), "billed-1", "only the transaction that acknowledged saved its document");
    });

    await step("strong: values of fields that were dropped and added again stay correct on every next owner", async () => {
      const rounds = 24;
      await ledger.write("/collections", { name: "prices", mode: "Schema", fields: [{ name: "sku", type: "Text", required: true }] });
      for (let i = 0; i < rounds; i++) {
        await ledger.write("/collections/prices/fields", { field: { name: `price_${i}`, type: "Text" } });
        await ledger.write("/collections/prices/documents", { id: `old-${i}`, sku: "old", [`price_${i}`]: "12 EUR" });
        expectJson(await clients[i % 3]!.delete(`${base}/collections/prices/fields/price_${i}`, { token }), 200, "drop price");
        await delay(i % 6);
        await ledger.write("/collections/prices/fields", { field: { name: `price_${i}`, type: "Whole" } });
        await ledger.write("/collections/prices/documents", { id: `new-${i}`, sku: "new", [`price_${i}`]: i + 10 });
      }
      for (const target of ["gru-2", "sjc-1", "gru-1"]) {
        await cluster.move("ledger", target);
        const owner = await cluster.ownerOf("ledger");
        const wrong: string[] = [];
        for (let i = 0; i < rounds; i++) {
          const value = obj((await ledger.read(`/collections/prices/documents/new-${i}`))["data"], "data")[`price_${i}`];
          if (value !== i + 10) wrong.push(`new-${i}=${String(value)}`);
        }
        equal(wrong.join(","), "", `confirmed prices on ${owner}`);
      }
    });

    await step("strong: fiscal numbers have no gap or repeat and races keep one winner while the owner moves", async () => {
      let done = false;
      const workers = [0, 1, 2, 3, 4, 5].map((w) => ledger.allocate(w, () => done));
      let moves = 0;
      for (const [target, lost] of [["gru-2"], ["sjc-1"], ["gru-1", '"backup":"'], ["gru-2"], ["gru-1", '"term":']] as const) {
        if (lost !== undefined) cluster.loseBrokerReply(lost);
        await ledger.race("item-1", async () => { if (await cluster.move("ledger", target) === 200) moves++; });
        await delay(250);
      }
      await ledger.write("/collections/slots/documents", { slot: "after-moves" });
      done = true;
      await Promise.all(workers);
      ok(moves >= 2, `only ${moves} of 5 moves finished`);
      const count = await ledger.verify("moves");
      console.log(`      moves=${moves} numbers=${count} acked=${ledger.acked.size} unavailable=${ledger.unavailable} undecided=${ledger.undecided}`);
    });

    await step("strong: every move of the owner finishes while customers write on all servers", async () => {
      let done = false;
      const workers = [0, 1, 2, 3, 4, 5].map((w) => ledger.allocate(w, () => done));
      const answers: number[] = [];
      for (let i = 0; i < 24; i++) {
        await ledger.race("item-1", async () => { answers.push(await cluster.move("ledger", ["gru-2", "sjc-1", "gru-1"][i % 3]!)); });
        await delay(250);
      }
      done = true;
      await Promise.all(workers);
      equal(answers.filter((status) => status !== 200).join(","), "", `answers of moves that did not finish, of ${answers.length} moves`);
      await ledger.verify("every move");
    });

    await step("strong: a frozen owner cannot commit or answer reads after another server took over", async () => {
      const stale = index(await cluster.ownerOf("ledger"));
      const before = await ledger.read("/collections/stock/documents/item-2");
      process.kill(nodes[stale]!.pid!, "SIGSTOP");
      const others = clients.filter((_, i) => i !== stale);
      await waitFor("another server takes over", 40_000, async () => {
        for (const c of others) {
          const res = await c.send("PATCH", `${base}/collections/stock/documents/item-2`, { token, json: { winner: "after-freeze" }, headers: { "X-TerraScale-Strong-Hop": "1" }, timeoutMs: 4_000 }).catch(() => undefined);
          if (res?.status === 200) return;
        }
        throw new Error("not yet");
      });
      const late = Promise.all([0, 1, 2, 3].map(() => clients[stale]!.send("PATCH", `${base}/collections/stock/documents/item-2`, {
        token, json: { winner: "stale" }, headers: { "If-Match": `"${str(before["updatedAt"], "at")}"`, "X-TerraScale-Strong-Hop": "1" }, timeoutMs: 15_000,
      }).catch(() => undefined)));
      const lateReads = Promise.all([0, 1, 2, 3].map(() => clients[stale]!.get(`${base}/collections/stock/documents/item-2`, { token, headers: { "X-TerraScale-Strong-Hop": "1" }, timeoutMs: 15_000 }).catch(() => undefined)));
      await delay(50);
      process.kill(nodes[stale]!.pid!, "SIGCONT");
      for (const res of await late) ok(res?.status !== 200, "the stale owner committed a write");
      for (const res of await lateReads) {
        if (res?.status === 200) equal(obj(obj(res.body, "doc")["data"], "data")["winner"], "after-freeze", "the stale owner answered an old read");
      }
      equal(obj((await ledger.read("/collections/stock/documents/item-2"))["data"], "data")["winner"], "after-freeze", "the new owner's write stays");
    });

    await step("strong: acknowledged writes survive an owner that is killed and loses its disk", async () => {
      for (let round = 0; round < 2; round++) {
        await ledger.write("/collections/slots/documents", { slot: `ready-${round}` });
        let done = false;
        const workers = [0, 1, 2, 3, 4, 5].map((w) => ledger.allocate(w, () => done));
        await delay(1_500);
        let victim = index(await cluster.ownerOf("ledger"));
        if (round === 1) {
          const next = nodes.findIndex((n, i) => i !== victim && n.spec.region === "gru");
          if (await cluster.move("ledger", nodes[next]!.spec.name) === 200) victim = next;
        }
        const stamps: number[] = [];
        const seen = setInterval(() => { if (killedAt > 0 && stamps.length === 0 && ledger.acked.size > ackedBefore) stamps.push(Date.now()); }, 10);
        let ackedBefore = Number.MAX_SAFE_INTEGER;
        let killedAt = 0;
        await ledger.race("item-3", async () => { if (round === 0) await delay(5); await nodes[victim]!.kill(); killedAt = Date.now(); await delay(100); ackedBefore = ledger.acked.size; });
        fs.rmSync(nodes[victim]!.spec.dataDir, { recursive: true, force: true });
        fs.mkdirSync(nodes[victim]!.spec.dataDir, { recursive: true });
        await waitFor("numbers continue after the kill", 60_000, async () => { if (ledger.acked.size <= ackedBefore + 8) throw new Error(`${ledger.acked.size}`); });
        clearInterval(seen);
        const outage = stamps[0]! - killedAt;
        done = true;
        await Promise.all(workers);
        const count = await ledger.verify(`kill ${round}`);
        console.log(`      killed ${nodes[victim]!.spec.name} with its disk: writes back after ${outage}ms, numbers=${count} acked=${ledger.acked.size} undecided=${ledger.undecided}`);
        nodes[victim]!.start();
        await nodes[victim]!.waitReady(startLimitMs);
        await ledger.race("item-3");
      }
    });

    await step("strong: a lone server goes on writing, the others catch up, and every message of a committed transaction arrives", async () => {
      const owner = index(await cluster.ownerOf("ledger"));
      const rest = [0, 1, 2].filter((i) => i !== owner);
      const one = rest.find((i) => i !== 2) ?? rest[0]!;
      await nodes[one]!.kill();
      const start = performance.now();
      for (let i = 0; i < 20; i++) expectJson(await clients[owner]!.post(`${base}/collections/slots/documents`, { id: `alone-${i}`, slot: `alone-${i}` }, { token, timeoutMs: 20_000 }), 201, "a write without the second server");
      console.log(`      20 writes right after the second server was killed took ${(performance.now() - start).toFixed(0)} ms`);
      await nodes[rest.find((i) => i !== one)!]!.kill();
      for (const i of rest) nodes[i]!.start();
      await Promise.all(rest.map((i) => nodes[i]!.waitReady(startLimitMs)));
      await ledger.write("/collections/slots/documents", { slot: "together" });
      await cluster.move("ledger", nodes[one]!.spec.name);
      for (let i = 0; i < 20; i++) await ledger.read(`/collections/slots/documents/alone-${i}`);
      const numbers = new Set<number>();
      await waitFor("every issued message", 40_000, async () => {
        const got = arr((await ledger.write("/queues/issued/receive", { limit: 100, visibilitySeconds: 120 }))["messages"], "messages");
        for (const message of got) {
          const number = Number(obj(obj(message, "message")["body"], "body")["number"]);
          numbers.add(number);
        }
        for (const id of ledger.acked.keys()) if (!numbers.has(Number(id.slice(4)))) throw new Error(`${numbers.size} received, ${id} missing`);
      }, 50);
      ok(!numbers.has(-1), "the rolled back message never appears");
      await ledger.verify("end");
    });
  } catch (error) {
    if (process.env["TS_STRONG_LOGS"] !== undefined) fs.writeFileSync(process.env["TS_STRONG_LOGS"], nodes.map((n) => n.logs.dump()).join("\n"));
    throw error;
  } finally {
    await cluster.stop();
  }
}
