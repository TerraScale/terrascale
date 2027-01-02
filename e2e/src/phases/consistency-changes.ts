import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { equal, obj, ok, str } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, type HttpClient, type HttpResponse } from "../http.ts";
import type { Step } from "../runner.ts";
import { startLimitMs } from "../server.ts";
import { delay, startStrongCluster, waitFor } from "../strong-cluster.ts";
import { findDatabaseFile, sqliteQuery } from "./queue-replication.ts";

const base = "/databases/till";
const code = (res: HttpResponse): string => {
  const body = res.body as { error?: { code?: string }; code?: string } | undefined;
  return body?.error?.code ?? body?.code ?? "";
};

export async function consistencyChangesPhase(_ctx: Context, step: Step): Promise<void> {
  const backups = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-backups-"));
  const cluster = await startStrongCluster(["gru", "gru", "sjc"], undefined, { TS_BACKUPS_DIR: backups, TS_OPLOG_RETENTION_SECONDS: "60", TS_OPLOG_PEER_HOLD_BOUND_SECONDS: "60", TS_OPLOG_COMPACTION_INTERVAL_SECONDS: "3" });
  const { nodes, clients, tenant } = cluster;
  const token = tenant.key;
  const saved = new Set<string>();
  let slowest = 0;
  let refused = 0;
  const refusals: string[] = [];
  let sent = 0;
  const send = (client: HttpClient, method: string, route: string, json?: unknown, headers?: Record<string, string>): Promise<HttpResponse | undefined> =>
    client.send(method, `${base}${route}`, { token, ...(json === undefined ? {} : { json }), ...(headers === undefined ? {} : { headers }), timeoutMs: 30_000 }).catch(() => undefined);
  const up = (): number[] => nodes.flatMap((n, i) => (n.pid === undefined ? [] : [i]));
  const eventually = (label: string, method: string, route: string, json?: unknown): Promise<Record<string, unknown>> => waitFor(label, 60_000, async () => {
    let last = "no server";
    for (const i of up()) {
      const res = await send(clients[i]!, method, route, json);
      if (res !== undefined && res.status < 300) return obj(res.body, label);
      last = `${res?.status} ${res?.text}`;
    }
    throw new Error(last);
  });
  const change = async (consistency: string, by = 0): Promise<number> => {
    const start = performance.now();
    await waitFor(`change to ${consistency}`, 90_000, async () => {
      const res = await send(clients[by]!, "PATCH", "", { consistency });
      if (res?.status !== 200) throw new Error(`${res?.status} ${res?.text}`);
      equal(obj(res.body, "database")["consistency"], consistency, "the answer has the new mode");
    });
    return performance.now() - start;
  };
  const writers = (): (() => Promise<void>) => {
    let done = false;
    const running = [0, 1, 2, 3, 4, 5].map(async (w) => {
      for (let i = 0; !done; i++) {
        const live = up();
        if (live.length === 0) return;
        const id = `w-${saved.size}-${sent++}-${w}`;
        const start = performance.now();
        const res = await send(clients[live[(w + i) % live.length]!]!, "POST", "/collections/sales/documents", { id, worker: w });
        if (res?.status === 201) {
          saved.add(id);
          slowest = Math.max(slowest, performance.now() - start);
        } else if (res !== undefined) {
          ok(res.status === 503, `a write answered ${res.status} ${res.text}`);
          refused++;
          refusals.push(`${nodes[live[(w + i) % live.length]!]!.spec.name} after ${(performance.now() - start).toFixed(0)} ms at ${new Date().toISOString().slice(11, 23)}: ${res.text.slice(0, 160)}`);
        }
        await delay(10);
      }
    });
    return async () => {
      done = true;
      await Promise.all(running);
    };
  };
  const everythingIsEverywhere = async (label: string): Promise<void> => {
    for (const i of up()) {
      await waitFor(`${label}: every saved document on ${nodes[i]!.spec.name}`, 60_000, async () => {
        const found = new Set<string>();
        for (let offset = 0; ; offset += 500) {
          const res = await send(clients[i]!, "GET", `/collections/sales/documents?limit=500&offset=${offset}&sort=id`);
          if (res?.status !== 200) throw new Error(`${res?.status} ${res?.text}`);
          const items = obj(res.body, "page")["items"] as { id: string }[];
          for (const item of items) found.add(item.id);
          if (items.length < 500) break;
        }
        const missing = [...saved].filter((id) => !found.has(id));
        if (missing.length > 0) throw new Error(`${missing.length} of ${saved.size} missing, first ${missing[0]}`);
      });
    }
  };
  const oneWinner = async (servers: readonly number[], rounds: number): Promise<void> => {
    for (let round = 0; round < rounds; round++) {
      const at = str((await eventually("stock", "GET", "/collections/stock/documents/last"))["updatedAt"], "updatedAt");
      const answers = await Promise.all([...servers, ...servers].map((i, n) => send(clients[i]!, "PATCH", "/collections/stock/documents/last", { winner: `${round}-${n}` }, { "If-Match": `"${at}"` })));
      equal(answers.filter((r) => r?.status === 200).length, 1, `one winner: ${answers.map((r) => r?.status).join(",")}`);
    }
  };
  const jobs = "/databases/jobs/queues/work";
  const message = (i: number): Promise<HttpResponse | undefined> => clients[i]!.post(`${jobs}/send`, { body: { n: 1 } }, { token, timeoutMs: 20_000 }).catch(() => undefined);
  const enqueue = (i: number): Promise<void> => waitFor(`a message through ${nodes[i]!.spec.name}`, 40_000, async () => {
    const res = await message(i);
    if (res === undefined || res.status >= 300) throw new Error(`${res?.status} ${res?.text}`);
  });
  const queueOwner = (): Promise<number> => waitFor("the queue owner", 20_000, async () => {
    for (const i of [0, 1]) if (nodes[i]!.pid !== undefined && (await clients[i]!.get(jobs, { token, headers: { "x-terrascale-queue-hop": "1" } })).status === 200) return i;
    throw new Error("none");
  });
  const read = (i: number, sql: string): string => sqliteQuery(`file:${findDatabaseFile(nodes[i]!.spec.dataDir, "_jobs.db")}?mode=ro`, sql);
  try {
    await step("changes: a database moves between all three modes while customers write, and keeps every saved document", async () => {
      expectJson(await clients[0]!.post("/databases", { name: "till", regions: ["gru", "sjc"] }, { token }), 201, "create till");
      expectJson(await clients[0]!.post("/databases", { name: "jobs", regions: ["gru"] }, { token }), 201, "create jobs");
      for (const i of [0, 1, 0]) await enqueue(i);
      await eventually("sales", "POST", "/collections", { name: "sales", mode: "Schema", fields: [{ name: "worker", type: "Whole" }] });
      await eventually("stock", "POST", "/collections", { name: "stock", mode: "Schema", fields: [{ name: "winner", type: "Text" }] });
      await eventually("last", "PUT", "/collections/stock/documents/last", { winner: "none" });
      for (const i of up()) await waitFor("collections everywhere", 20_000, async () => { if ((await send(clients[i]!, "GET", "/collections/stock/documents/last"))?.status !== 200) throw new Error("not yet"); });
      const stop = writers();
      const times: string[] = [];
      for (const [i, mode] of ["regional", "strong", "eventual", "strong", "regional", "eventual", "regional"].entries()) {
        await delay(700);
        times.push(`${mode} ${(await change(mode, i % 3)).toFixed(0)}`);
        for (const c of clients) equal(obj((await send(c, "GET", ""))!.body, "database")["consistency"], mode, "every server has the new mode when the change answers");
        if (mode !== "eventual") await oneWinner(mode === "strong" ? [0, 1, 2] : [0, 1], 5);
      }
      await stop();
      console.log(`      changes in ms: ${times.join(", ")}; ${saved.size} saved, ${refused} refused, slowest write ${slowest.toFixed(0)} ms`);
      equal(refused, 0, `no write is refused during a change: ${refusals.slice(0, 5).join("; ")}`);
      ok(saved.size > 100, "customers wrote during the changes");
      await everythingIsEverywhere("changes");
    });

    await step("changes: servers restart one after another and writes go on", async () => {
      refused = 0;
      slowest = 0;
      const before = saved.size;
      const stop = writers();
      await delay(500);
      for (const i of [0, 1]) {
        await nodes[i]!.stop();
        nodes[i]!.start();
        await nodes[i]!.waitReady(startLimitMs);
      }
      await stop();
      console.log(`      ${saved.size - before} saved during two restarts, ${refused} refused, slowest write ${slowest.toFixed(0)} ms`);
      ok(slowest < 8_000, `a write waited ${slowest.toFixed(0)} ms`);
      await everythingIsEverywhere("restarts");
      await oneWinner([0, 1], 5);
    });

    await step("changes: a server that is offline does not stop writes, and a change waits for it", async () => {
      await nodes[1]!.kill();
      const start = performance.now();
      const res = await send(clients[0]!, "POST", "/collections/sales/documents", { id: "first-alone", worker: 1 });
      const first = performance.now() - start;
      if (res?.status !== 201) await eventually("write alone", "PUT", "/collections/sales/documents/first-alone", { worker: 1 });
      saved.add("first-alone");
      console.log(`      first write after the kill: ${res?.status} in ${first.toFixed(0)} ms, any server ${(performance.now() - start).toFixed(0)} ms`);
      const not = (await send(clients[0]!, "PATCH", "", { consistency: "strong" }))!;
      equal(code(not), "strong_consistency_unavailable", `a change needs every server: ${not.text}`);
      const stop = writers();
      await delay(2_000);
      nodes[1]!.start();
      await nodes[1]!.waitReady(startLimitMs);
      await nodes[0]!.kill();
      await delay(8_000);
      nodes[0]!.start();
      await nodes[0]!.waitReady(startLimitMs);
      await stop();
      await everythingIsEverywhere("alone in turns");
      await oneWinner([0, 1], 5);
    });

    await step("changes: a restore works in every mode and later writes stay", async () => {
      for (const mode of ["regional", "strong", "eventual"]) {
        await change(mode);
        const kept = `kept-${mode}`;
        await eventually(kept, "PUT", `/collections/sales/documents/${kept}`, { worker: 7 });
        saved.add(kept);
        await everythingIsEverywhere(`before the backup in ${mode}`);
        const backup = str((await eventually("backup", "POST", "/backups", {}))["id"], "backup id");
        await eventually("gone", "PUT", `/collections/sales/documents/gone-${mode}`, { worker: 8 });
        const start = performance.now();
        await waitFor(`restore in ${mode}`, 60_000, async () => {
          const res = await send(clients[0]!, "POST", `/backups/${backup}/restore`, {});
          if (res?.status !== 200) throw new Error(`${res?.status} ${res?.text}`);
        });
        console.log(`      restore in ${mode}: ${(performance.now() - start).toFixed(0)} ms`);
        for (const c of clients) await waitFor("the restored content is everywhere", 60_000, async () => {
          const gone = await send(c, "GET", `/collections/sales/documents/gone-${mode}`);
          if (gone?.status !== 404) throw new Error(`${gone?.status} ${gone?.text}`);
        });
        for (const [i] of clients.entries()) {
          const id = `after-${mode}-${i}`;
          await waitFor(id, 30_000, async () => { const res = await send(clients[i]!, "PUT", `/collections/sales/documents/${id}`, { worker: i }); if (res === undefined || res.status >= 300) throw new Error(`${res?.status} ${res?.text}`); });
          saved.add(id);
        }
        await everythingIsEverywhere(`after the restore in ${mode}`);
        if (mode !== "eventual") await oneWinner([0, 1], 3);
      }
    });

    await step("changes: a server that dies in the middle of a change leaves one mode and all saved documents", async () => {
      const outcomes: string[] = [];
      for (const [round, mode] of ["regional", "strong", "eventual", "regional", "strong", "regional"].entries()) {
        const stop = writers();
        const victim = round % 2;
        const asked = send(clients[victim]!, "PATCH", "", { consistency: mode });
        await delay([5, 40, 120, 160, 200, 240][round]!);
        await nodes[victim]!.kill();
        await asked;
        nodes[victim]!.start();
        await nodes[victim]!.waitReady(startLimitMs);
        const start = performance.now();
        await eventually("writes go on", "PUT", `/collections/sales/documents/again-${round}`, { worker: 9 });
        saved.add(`again-${round}`);
        console.log(`      killed during the change to ${mode}: writes again ${(performance.now() - start).toFixed(0)} ms after the restart`);
        const agreed = await waitFor("one mode everywhere", 90_000, async () => {
          const modes = await Promise.all(clients.map(async (c) => obj((await send(c, "GET", ""))!.body, "database")["consistency"]));
          if (new Set(modes).size !== 1) throw new Error(modes.join(","));
          return String(modes[0]);
        });
        await stop();
        outcomes.push(`${mode}: ${agreed} (${(performance.now() - start).toFixed(0)} ms)`);
        await change(mode, 1);
        await everythingIsEverywhere(`died ${round}`);
        if (mode !== "eventual") await oneWinner([0, 1], 3);
      }
      console.log(`      ${outcomes.join("; ")}`);
    });

    await step("changes: a server that stops leaves its queue to a server that was killed just before", async () => {
      const owner = await queueOwner();
      const other = 1 - owner;
      await nodes[other]!.kill();
      const killed = performance.now();
      nodes[other]!.start();
      await nodes[other]!.waitReady(startLimitMs);
      await delay(Math.max(0, 11_000 - (performance.now() - killed)));
      process.kill(nodes[owner]!.pid!, "SIGTERM");
      equal((await nodes[owner]!.waitExit(30_000))?.code, 0, "the owner stops by itself");
      await enqueue(other);
      console.log(`      messages again ${(performance.now() - killed).toFixed(0)} ms after the kill`);
      equal(await queueOwner(), other, "the server that is up has the queue");
      nodes[owner]!.start();
      await nodes[owner]!.waitReady(startLimitMs);
    });

    await step("changes: a database with old and new queue messages of both servers gets its second copy at once", async () => {
      await waitFor("the first queue changes left the log", 120_000, async () => {
        await enqueue(0);
        await delay(4_000);
        const kept = [0, 1].filter((i) => Number(read(i, "SELECT COALESCE((SELECT value FROM _ts_meta WHERE key = 'queue_oplog_compacted_through'), 0);")) === 0);
        if (kept.length > 0) throw new Error(`still kept on ${kept.join(",")}`);
      });
      await enqueue(0);
      const owner = await queueOwner();
      const other = 1 - owner;
      await nodes[owner]!.stop();
      await enqueue(other);
      nodes[owner]!.start();
      await nodes[owner]!.waitReady(startLimitMs);
      await waitFor("the switch", 40_000, async () => {
        const res = await clients[other]!.send("PATCH", "/databases/jobs", { token, json: { consistency: "regional" }, timeoutMs: 40_000 });
        if (res.status !== 200) throw new Error(`${res.status} ${res.text}`);
      });
      const start = performance.now();
      await enqueue(other);
      await waitFor("both servers hold every message", 15_000, async () => {
        const [a, b] = [0, 1].map((i) => read(i, "SELECT version || '/' || jobs FROM _ts_queues;"));
        if (a !== b) throw new Error(`${a} and ${b}`);
      });
      for (const i of [0, 1]) await waitFor("each server has read the other", 15_000, async () => {
        const [cursor, last] = read(i, `SELECT COALESCE((SELECT last_seq FROM _ts_peer_cursors WHERE peer_node = '${nodes[1 - i]!.spec.name}'), 0);`).concat("/", read(1 - i, "SELECT COALESCE(MAX(seq), 0) FROM _ts_oplog;")).split("/").map(Number);
        if (cursor === 0 || last! - cursor! > 5) throw new Error(`read ${cursor} of ${last}`);
      });
      console.log(`      both copies equal ${(performance.now() - start).toFixed(0)} ms after the switch`);
    });

    await step("changes: a restore opens a database whose newest copy was lost with its disk", async () => {
      await change("strong");
      await cluster.move("till", "gru-1");
      await everythingIsEverywhere("before the backup");
      const backup = str((await eventually("backup", "POST", "/backups", {}))["id"], "backup id");
      await Promise.all([nodes[1]!.kill(), nodes[2]!.kill()]);
      await waitFor("written alone", 30_000, async () => { if ((await send(clients[0]!, "PUT", "/collections/sales/documents/only-here", { worker: 1 }))?.status !== 200) throw new Error("not yet"); }).catch(() => undefined);
      await nodes[0]!.kill();
      fs.rmSync(nodes[0]!.spec.dataDir, { recursive: true, force: true });
      fs.mkdirSync(nodes[0]!.spec.dataDir, { recursive: true });
      for (const n of nodes) n.start();
      await Promise.all(nodes.map((n) => n.waitReady(startLimitMs)));
      await waitFor("restore", 90_000, async () => {
        const res = await send(clients[1]!, "POST", `/backups/${backup}/restore`, {});
        if (res?.status !== 200) throw new Error(`${res?.status} ${res?.text}`);
      });
      await eventually("open again", "PUT", "/collections/sales/documents/open-again", { worker: 1 });
      saved.add("open-again");
      await everythingIsEverywhere("opened again");
      await oneWinner([0, 1, 2], 3);
    });

    await step("changes: a strong database opens again when its second server was lost and the answers of the ownership store did not arrive", async () => {
      const names = Array.from({ length: 6 }, (_, n) => `quiet${n}`);
      const put = async (by: number, name: string, id: string): Promise<number | undefined> =>
        (await clients[by]!.send("PUT", `/databases/${name}/collections/c/documents/${id}`, { token, json: { id }, timeoutMs: 15_000 }).catch(() => undefined))?.status;
      const written = (label: string, by: number, name: string, id: string): Promise<void> => waitFor(label, 40_000, async () => {
        const status = await put(by, name, id);
        if (status === undefined || status >= 300) throw new Error(`${name}: ${status}`);
      });
      await Promise.all(names.map(async (name) => {
        for (const [route, json] of [["/databases", { name, regions: ["gru", "sjc"], consistency: "strong" }], [`/databases/${name}/collections`, { name: "c", mode: "Schemaless" }]] as const) await waitFor(`${name} ${route}`, 60_000, async () => {
          const res = await clients[0]!.send("POST", route, { token, json, timeoutMs: 20_000 });
          if (res.status !== 201 && res.status !== 409) throw new Error(`${res.status} ${res.text}`);
        });
        await written("the first write", 0, name, "first");
        await waitFor(`gru-2 decides for ${name} and gru-1 is the second server`, 60_000, async () => {
          const last = nodes[1]!.logs.dump().split("\n").filter((line) => line.includes(`_${name} (strong) is served here`)).at(-1);
          if (last?.includes("with backup gru-1") !== true) throw new Error(`${await cluster.move(name, "gru-2")} ${last}`);
        });
        await written("a write with both", 1, name, "both");
      }));
      await nodes[0]!.kill();
      cluster.muteBroker(1, true);
      try {
        await Promise.all(names.map((name) => put(1, name, "unanswered")));
        await delay(9_000);
      } finally {
        cluster.muteBroker(1, false);
      }
      await delay(9_000);
      nodes[0]!.start();
      await nodes[0]!.waitReady(startLimitMs);
      for (const name of names) await written(`${name} takes writes again`, 1, name, "after");
      for (const name of names) for (const [i, client] of clients.entries()) for (const id of ["first", "both", "after"]) await waitFor(`${id} of ${name} on server ${i}`, 40_000, async () => expectJson(await client.get(`/databases/${name}/collections/c/documents/${id}`, { token }), 200, id));
    });
  } catch (error) {
    if (process.env["TS_STRONG_LOGS"] !== undefined) fs.writeFileSync(process.env["TS_STRONG_LOGS"], nodes.map((n) => n.logs.dump()).join("\n"));
    throw error;
  } finally {
    await cluster.stop();
    fs.rmSync(backups, { recursive: true, force: true });
  }
}
