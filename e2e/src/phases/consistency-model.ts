import fs from "node:fs";
import { equal, obj, ok } from "../assert.ts";
import type { Context } from "../context.ts";
import type { HttpClient, HttpResponse } from "../http.ts";
import type { Step } from "../runner.ts";
import { startLimitMs } from "../server.ts";
import { startStrongCluster, type StrongCluster, waitFor } from "../strong-cluster.ts";

type Values = Record<string, unknown>;
const seconds = Number(process.env["TS_E2E_MODEL_SECONDS"] ?? 25);
const base = "/databases/model";
const pick = <T>(items: readonly T[]): T => items[Math.floor(Math.random() * items.length)]!;
const shown = (values: Values | undefined): string => JSON.stringify(Object.entries(values ?? {}).filter(([, v]) => v !== null && v !== undefined).sort());

async function compareWithModel(mode: "strong" | "regional", regions: readonly string[]): Promise<string> {
  const cluster = await startStrongCluster(regions, (from, to) => (from === to ? 0.5 : 40));
  const token = cluster.tenant.key;
  const model = new Map<string, Values>();
  const types = new Map<string, string>([["k", "Text"]]);
  let count = 0;
  let moves = 0;
  let kills = 0;
  let uncertain = false;
  const trace = process.env["TS_E2E_MODEL_TRACE"] !== undefined;
  let slowest = { ms: 0, what: "" };
  const timed = async <T>(what: string, work: () => Promise<T>): Promise<T> => {
    const start = performance.now();
    try {
      return await work();
    } finally {
      const ms = performance.now() - start;
      if (ms > slowest.ms) slowest = { ms, what };
      if (trace && ms > 3_000) console.log(`[${mode}] ${what} took ${(ms / 1_000).toFixed(1)} s (moves ${moves}, kills ${kills})`);
    }
  };
  const away = mode === "regional" ? "sjc" : "";
  const serversOf = (region: string): HttpClient[] => cluster.clients.filter((_, i) => cluster.nodes[i]!.pid !== undefined && (mode !== "regional" || cluster.nodes[i]!.spec.region === region));
  const sendFrom = async (region: string, method: string, path: string, json?: unknown): Promise<HttpResponse> => {
    uncertain = false;
    return timed(`${method} ${path}`, () => waitFor(`${method} ${path}`, 90_000, async () => {
      const servers = serversOf(region);
      if (servers.length === 0) throw new Error("no server runs");
      const res = await pick(servers).send(method, base + path, { token, ...(json === undefined ? {} : { json }), timeoutMs: 8_000 }).catch((error: unknown) => {
        uncertain = true;
        throw error;
      });
      if (method === "GET" && res.status === 500 && res.text.includes("storage_error")) throw new Error(res.text);
      if (res.status === 503) {
        uncertain ||= !res.text.includes("strong_owner_unavailable");
        throw new Error(res.text);
      }
      return res;
    }, 15));
  };
  const send = (method: string, path: string, json?: unknown): Promise<HttpResponse> => sendFrom("gru", method, path, json);
  const must = async (allowed: readonly number[], method: string, path: string, json?: unknown): Promise<void> => {
    const res = await send(method, path, json);
    if (uncertain && [400, 404, 409].includes(res.status) && path.includes("/fields")) return;
    if (!allowed.includes(res.status)) throw new Error(`operation ${count} ${method} ${path}: ${res.status} ${res.text}`);
  };
  const valueOf = (type: string, i: number): unknown => (type === "Whole" ? i : type === "Bool" ? i % 2 === 0 : type === "Ref" ? pick(["p0", "p1", "p2"]) : `v${i}`);
  const document = (i: number): Values => Object.fromEntries([...types].filter(([name]) => name === "k" || Math.random() < 0.6).map(([name, type]) => [name, valueOf(type, i)]));
  const id = (): string => `d${Math.floor(Math.random() * 60)}`;
  const put = async (target: string, values: Values): Promise<void> => {
    await must([200, 201], "PUT", `/collections/c/documents/${target}`, values);
    model.set(target, values);
  };
  const changeField = async (i: number): Promise<void> => {
    const name = `f${Math.floor(Math.random() * 5)}`;
    if (types.get(name) === "Ref") return;
    const add = async (type: string): Promise<void> => {
      await must([200], "POST", "/collections/c/fields", { field: { name, type, ...(type === "Ref" ? { refCollection: "parents" } : {}) } });
      types.set(name, type);
    };
    if (!types.has(name)) return add(Math.random() < 0.1 ? "Ref" : pick(["Text", "Whole", "Bool"]));
    await must([200], "DELETE", `/collections/c/fields/${name}`);
    types.delete(name);
    for (const values of model.values()) delete values[name];
    if (Math.random() < 0.3) return;
    const type = pick(["Text", "Whole", "Bool"]);
    await add(type);
    for (let n = 0; n < 2; n++) await put(id(), { k: `again-${i}`, [name]: valueOf(type, i + n) });
  };
  const step = async (): Promise<void> => {
    const i = count++;
    const kind = Math.random();
    if (kind < 0.12) return changeField(i);
    if (kind < 0.5) return put(id(), document(i));
    const target = id();
    if (kind < 0.75) {
      const patch = document(i);
      const known = model.get(target);
      await must(known === undefined ? [404] : [200], "PATCH", `/collections/c/documents/${target}`, patch);
      if (known !== undefined) Object.assign(known, patch);
    } else if (kind < 0.85) {
      await must([200, 204, 404], "DELETE", `/collections/c/documents/${target}`);
      model.delete(target);
    } else {
      const other = id();
      const [first, second] = [document(i), document(i + 1)];
      await must([200], "POST", "/transactions", { operations: [{ op: "Upsert", collection: "c", id: target, data: first }, { op: "Upsert", collection: "c", id: other, data: second }] });
      model.set(target, first);
      model.set(other, second);
    }
  };
  try {
    const created = await cluster.clients[0]!.post("/databases", { name: "model", regions: [...new Set(regions)], consistency: mode }, { token });
    equal(created.status, 201, `create ${mode} database`);
    await must([201], "POST", "/collections", { name: "parents", mode: "Schema", fields: [{ name: "t", type: "Text" }] });
    for (const parent of ["p0", "p1", "p2"]) await must([201], "POST", "/collections/parents/documents", { id: parent, t: "x" });
    await must([201], "POST", "/collections", { name: "c", mode: "Schema", fields: [{ name: "k", type: "Text", required: true }] });
    cluster.losePushes(0.3);
    let nextKill = Date.now() + 4_000;
    let busy = away !== "";
    const elsewhere = new Map<string, string>();
    const neighbour = (async () => {
      for (let n = 0; busy; n++) {
        const target = `away-${Math.floor(Math.random() * 40)}`;
        const names = [...types.keys()].filter((name) => name !== "k");
        const extra = names.length > 0 && Math.random() < 0.7 ? pick(names) : undefined;
        const servers = serversOf(away);
        if (servers.length === 0) return;
        const res = await pick(servers).send("PUT", `${base}/collections/c/documents/${target}`, { token, json: { k: `n${n}`, ...(extra === undefined ? {} : { [extra]: valueOf(types.get(extra) ?? "Text", n) }) }, timeoutMs: 8_000 }).catch(() => undefined);
        if (res !== undefined && res.status < 300) elsewhere.set(target, `n${n}`);
        else if (res === undefined || (res.status === 503 && !res.text.includes("strong_owner_unavailable"))) elsewhere.delete(target);
        await new Promise((resolve) => setTimeout(resolve, 5));
      }
    })();
    const end = Date.now() + seconds * 1_000;
    while (Date.now() < end || moves < 3 || kills < 2) {
      for (let n = 0; n < 30; n++) await step();
      const living = cluster.nodes.filter((node) => node.pid !== undefined);
      if (Date.now() >= nextKill && moves > kills && living.length === cluster.nodes.length) {
        const victim = pick(cluster.nodes.filter((node) => node.spec.region === "gru"));
        const wipe = kills++ % 3 === 1;
        await victim.kill();
        if (wipe) {
          fs.rmSync(victim.spec.dataDir, { recursive: true, force: true });
          fs.mkdirSync(victim.spec.dataDir, { recursive: true });
        }
        for (let n = 0; n < 5; n++) await step();
        victim.start();
        await timed(`restart of ${victim.spec.name}${wipe ? " without its disk" : ""}`, () => victim.waitReady(startLimitMs));
        nextKill = Date.now() + 9_000;
      } else if (await timed("move", () => cluster.move("model", pick(living).spec.name)) === 200) moves++;
      for (const [target, asked] of [...elsewhere]) {
        const res = await sendFrom(away, "GET", `/collections/c/documents/${target}`);
        if (!elsewhere.has(target)) continue;
        equal(res.status, 200, `${mode}: ${target}, confirmed in the other region, after ${moves} moves and ${kills} kills: ${res.text.slice(0, 300)}`);
        const seen = Number(String(obj(obj(res.body, "document")["data"], "data")["k"]).slice(1));
        ok(seen >= Number(asked.slice(1)), `${mode}: ${target} in the other region went back to n${seen} from ${asked}`);
      }
      for (const [target, values] of model) {
        const res = await send("GET", `/collections/c/documents/${target}`);
        const got = res.status === 200 ? shown(obj(obj(res.body, "document")["data"], "data")) : `${res.status} ${res.text.slice(0, 300)}`;
        equal(got, shown(values), `${mode}: ${target} after ${count} operations and ${moves} moves`);
      }
    }
    busy = false;
    await neighbour;
    ok(kills > 0, `${mode}: no server was killed`);
    return `${mode}: ${count} operations, ${moves} moves, ${kills} kills, ${model.size} documents equal to what was confirmed, ${elsewhere.size} kept in the other region`;
  } catch (error) {
    const lines = cluster.nodes.flatMap((node) => node.logs.dump().split("\n").filter((line) => line.includes('"LogLevel":"Error"')).slice(-5).map((line) => `${node.spec.name} ${line.slice(0, 600)}`));
    throw new Error(`${error instanceof Error ? error.message : String(error)}\n${lines.join("\n")}`);
  } finally {
    await cluster.stop();
  }
}

type ServerNode = StrongCluster["nodes"][number];

async function rebuildWhileAnotherIsAway(mode: "strong" | "regional"): Promise<string> {
  const cluster = await startStrongCluster(["gru", "gru", "gru"]);
  const { key: token } = cluster.tenant;
  const [rebuilt, second, third] = cluster.nodes as [ServerNode, ServerNode, ServerNode];
  const base = "/databases/kept/collections";
  const written = new Map<string, number>();
  const restart = async (node: ServerNode): Promise<void> => {
    node.start();
    await node.waitReady(startLimitMs);
  };
  const ask = (what: string, method: string, path: string, json?: unknown): Promise<HttpResponse> => waitFor(what, 90_000, async () => {
    const client = pick(cluster.clients.filter((_, i) => cluster.nodes[i]!.pid !== undefined));
    const res = await client.send(method, path, { token, ...(json === undefined ? {} : { json }), timeoutMs: 8_000 });
    if (res.status >= 300) throw new Error(`${res.status} ${res.text}`);
    return res;
  }, 25);
  const write = async (name: string, amount: number): Promise<void> => {
    for (let n = 0; n < amount; n++) {
      await ask(`write ${name}-${n}`, "PUT", `${base}/c/documents/${name}-${n}`, { n });
      written.set(`${name}-${n}`, n);
    }
  };
  const own = (node: ServerNode): Promise<void> => waitFor(`${node.spec.name} owns the database`, 60_000, async () => {
    if (await cluster.ownerOf("kept") === node.spec.name) return;
    const status = await cluster.move("kept", node.spec.name);
    if (status !== 200) throw new Error(`move answered ${status}`);
  }, 200);
  try {
    await ask("create the database", "POST", "/databases", { name: "kept", regions: ["gru"], consistency: mode });
    await ask("create the collection", "POST", base, { name: "c", mode: "Schema", fields: [{ name: "n", type: "Whole" }] });
    await write("first", 5);
    await own(second);
    await rebuilt.kill();
    await restart(rebuilt);
    await own(rebuilt);
    await write("early", 10);
    await waitFor(`${third.spec.name} holds the early writes`, 30_000, async () => {
      const res = await cluster.clients[2]!.get(`${base}/c/documents/early-9`, { token });
      if (res.status !== 200) throw new Error(String(res.status));
    });
    await own(second);
    await third.kill();
    await write("missed", 30);
    await rebuilt.kill();
    fs.rmSync(rebuilt.spec.dataDir, { recursive: true, force: true });
    fs.mkdirSync(rebuilt.spec.dataDir, { recursive: true });
    await restart(rebuilt);
    await own(rebuilt);
    await own(second);
    await rebuilt.kill();
    await restart(rebuilt);
    await own(rebuilt);
    await write("late", 5);
    await second.kill();
    await restart(third);
    await write("last", 1);
    await own(third);
    const lost: string[] = [];
    for (const [name] of written) {
      const status = await waitFor(`read ${name}`, 30_000, async () => {
        const res = await cluster.clients[2]!.get(`${base}/c/documents/${name}`, { token });
        if (res.status === 503) throw new Error(res.text);
        return res.status;
      });
      if (status !== 200) lost.push(name);
    }
    equal(lost.join(","), "", `${mode}: confirmed writes missing on ${third.spec.name}`);
    return `${mode}: ${written.size} confirmed writes kept on the server that was away`;
  } catch (error) {
    const lines = cluster.nodes.flatMap((node) => node.logs.dump().split("\n").filter((line) => /"EventId":760[1-8]/.test(line)).map((line) => `${/"Timestamp":"([^"]*)"/.exec(line)?.[1] ?? ""} ${node.spec.name} ${/"Message":"([^"]*)"/.exec(line)?.[1] ?? ""}`)).sort().slice(-40);
    throw new Error(`${mode}: ${error instanceof Error ? error.message : String(error)}\n${lines.join("\n")}`);
  } finally {
    await cluster.stop();
  }
}

export async function consistencyModelPhase(_ctx: Context, step: Step): Promise<void> {
  await step("consistency: a server that was away gets every confirmed write from a rebuilt server", async () => {
    for (const result of await Promise.all([rebuildWhileAnotherIsAway("strong"), rebuildWhileAnotherIsAway("regional")])) console.log(`      ${result}`);
  });
  await step("consistency: with lost pushes, schema changes and owner moves every document equals what was confirmed", async () => {
    const results = await Promise.all([compareWithModel("strong", ["gru", "gru", "sjc"]), compareWithModel("regional", ["gru", "gru", "gru", "sjc", "sjc"])]);
    for (const result of results) console.log(`      ${result}`);
  });
}
