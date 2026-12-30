import { createHash, randomBytes } from "node:crypto";
import fs from "node:fs";
import http from "node:http";
import path from "node:path";
import type { JsonObject } from "../src/assert.ts";
import { expectJson } from "../src/http.ts";
import { compareServers, databaseFiles, openToRead, summary } from "./compare.ts";
import { copyTree, delay, Fleet, regionOf, snapshotDir, until, work } from "./fleet.ts";
import { Load, type Lost } from "./load.ts";
import { readScene, settled, unread, webhookPort, type SceneState } from "./scene.ts";

const failure = (error: Error): string => String((error as { code?: unknown }).code ?? (error.cause as { code?: unknown } | undefined)?.code ?? error.name).replace(/^(ECONNREFUSED|ConnectionRefused|TypeError)$/, "no answer").replace(/^23$/, "timeout");
const log = (text: string): void => console.log(`${new Date().toISOString().slice(11, 19)}  ${text}`);
const seconds = (ms: number): string => `${(ms / 1000).toFixed(1)} s`;

const problems: string[] = [];
const problem = (text: string): void => {
  problems.push(text);
  console.log(`    PROBLEM ${text}`);
};

type Stage = { readonly fleet: Fleet; readonly scene: SceneState; readonly hooks: Map<string, number>; readonly expected: (database: string, region: string) => boolean };

async function onStage(name: string, servers: readonly string[], body: (stage: Stage) => Promise<void>): Promise<void> {
  const dir = path.join(work, `run-${name}`);
  fs.rmSync(dir, { recursive: true, force: true });
  await copyTree(snapshotDir, dir);
  const fleet = new Fleet(dir);
  const scene = readScene(dir);
  const hooks = new Map<string, number>();
  const receiver = http.createServer((request, response) => {
    const chunks: Buffer[] = [];
    request.on("data", (chunk: Buffer) => chunks.push(chunk));
    request.on("end", () => {
      const id = (JSON.parse(Buffer.concat(chunks).toString("utf8")) as { id: string }).id;
      hooks.set(id, (hooks.get(id) ?? 0) + 1);
      response.writeHead(200).end();
    });
  });
  await new Promise<void>((resolve) => receiver.listen(webhookPort, "127.0.0.1", resolve));
  try {
    await fleet.brokers();
    for (const server of servers) await fleet.define(server);
    await fleet.list(servers);
    for (const server of servers) fleet.start(server);
    await Promise.all(servers.map((server) => fleet.node(server).waitReady(180_000)));
    await settled(fleet, servers, 180_000);
    await delay(6_000);
    log(`${name}: ${servers.join(", ")} run and are caught up`);
    await body({ fleet, scene, hooks, expected: (database, region) => scene.databases[database]?.regions.includes(region) ?? true });
  } finally {
    await fleet.close();
    receiver.close();
    if (process.env["TS_REHEARSAL_KEEP"] === undefined) fs.rmSync(dir, { recursive: true, force: true });
  }
}

function watchCustomer({ fleet, scene }: Stage, server: string): { readonly stop: () => Promise<string[]> } {
  const [pro, big] = [scene.customers[0]!, scene.customers[1]!];
  const base = `/projects/${big.project}/databases`;
  const asks: Record<string, () => Promise<{ status: number; text: string }>> = {
    "is it ready": () => fleet.http(server).get("/ready", { timeoutMs: 4_000 }),
    "read a document": () => fleet.http(server).get(`${base}/all1/collections/items/documents/all1-00005`, { token: big.key, timeoutMs: 12_000 }),
    "read, made again": () => fleet.http(server).get(`${base}/old1/collections/items/documents/old1-00005`, { token: big.key, timeoutMs: 12_000 }),
    "write a document": () => fleet.http(server).post(`${base}/all5/collections/items/documents`, { n: -1 }, { token: big.key, timeoutMs: 12_000 }),
    "the paid plan": async () => {
      const answer = await fleet.http(server).get("/billing/subscription", { token: pro.token, timeoutMs: 12_000 });
      return { status: answer.status, text: answer.status === 200 ? String((answer.body as JsonObject)["planSlug"]) : answer.text };
    },
    "a tenant database": () => fleet.http(server).get(`${base}/${scene.tenantDatabases[1] ?? ""}/collections/part_000/documents/t1`, { token: scene.tenantKey, timeoutMs: 12_000 }),
    "an ended key": () => fleet.http(server).get(`${base}/all1/collections/items/documents/all1-00005`, { token: scene.endedKey, timeoutMs: 12_000 }),
  };
  const begun = performance.now();
  let running = true;
  const seen: string[] = [];
  const loops = Object.entries(asks).map(async ([what, ask]) => {
    let last = "";
    let slowest = 0;
    let since = 0;
    let count = 0;
    while (running) {
      const at = performance.now();
      const answer = await ask().then(({ status, text }) => `${status}${status < 300 && what !== "the paid plan" ? "" : ` ${/"code":"([a-z_]+)"/.exec(text)?.[1] ?? text.slice(0, 40)}`}`, (error: Error) => failure(error));
      const took = performance.now() - at;
      if (answer !== last) {
        if (last !== "") seen.push(`${what.padEnd(18)} ${seconds(since).padStart(7)} to ${seconds(at - begun).padStart(7)}  ${last}  (${count} times, slowest ${Math.round(slowest)} ms)`);
        [last, since, slowest, count] = [answer, at - begun, 0, 0];
      }
      slowest = Math.max(slowest, took);
      count++;
      await delay(100);
    }
    seen.push(`${what.padEnd(18)} ${seconds(since).padStart(7)} to     end  ${last}  (${count} times, slowest ${Math.round(slowest)} ms)`);
  });
  return { stop: async () => { running = false; await Promise.all(loops); return seen.sort(); } };
}

async function sweep({ fleet, scene, expected }: Stage, server: string): Promise<void> {
  const wrong: string[] = [];
  const begun = performance.now();
  let slowest = { ms: 0, name: "" };
  for (const [key, each] of Object.entries(scene.databases)) {
    if (!expected(key, regionOf(server))) continue;
    const name = key.slice(29);
    const collection = each.kind.startsWith("tenant") ? "part_000" : "items";
    const at = performance.now();
    const answer = await fleet.http(server).get(`/projects/${each.project}/databases/${name}/collections/${collection}/count`, { token: each.token, timeoutMs: 60_000 }).catch((error: Error) => ({ status: 0, text: error.name, body: undefined }));
    const ms = performance.now() - at;
    if (ms > slowest.ms) slowest = { ms, name };
    const count = answer.status === 200 ? Number((answer.body as JsonObject)["count"]) : -1;
    if (count < each.docs) wrong.push(`${name} (${each.kind}): ${answer.status === 200 ? `${count} of ${each.docs}` : `${answer.status} ${answer.text.slice(0, 90)}`} after ${Math.round(ms)} ms`);
  }
  log(`first look at every database on ${server} right after it was ready: ${wrong.length} wrong, took ${seconds(performance.now() - begun)}, slowest ${slowest.name} ${Math.round(slowest.ms)} ms`);
  for (const line of wrong) console.log(`    WRONG ${line}`);
}

const readRows = (file: string, sql: string): unknown[] => {
  const db = openToRead(file);
  try {
    return db.prepare(sql).all();
  } catch (error) {
    return [String(error)];
  } finally {
    db.close();
  }
};

const housekeeping = new Set(["_ts_queue_lines", "_ts_oplog", "file_oplog", "_ts_db_tombstones"]);

async function same(stage: Stage, servers: readonly string[], reference: string, limit = 120_000): Promise<void> {
  const begun = performance.now();
  const cold = Object.entries(stage.scene.databases).filter(([, each]) => each.kind.startsWith("cold")).map(([key]) => key);
  const compare = (): ReturnType<typeof compareServers> => {
    const found = compareServers(stage.fleet.dir, servers, stage.expected, reference);
    return { ...found, absent: found.absent.filter((place) => !cold.some((key) => place.startsWith(`${key} on `))) };
  };
  let result = compare();
  let took = performance.now() - begun;
  for (let before = "", still = 0; (result.differences.some((each) => !housekeeping.has(each.table)) || (result.absent.length > 0 && still < 2)) && performance.now() - begun < limit && (still < 2 || limit > 200_000); ) {
    const text = summary(result, 0);
    log(`still different after ${seconds(performance.now() - begun)}: ${result.differences.filter((each) => !housekeeping.has(each.table)).map((each) => `${each.database.replace(/^p_[0-9A-Z]{26}_/, "")}.${each.table} ${each.server.split(" ")[0]} -${each.missing} +${each.extra}`).slice(0, 10).join(", ")}${result.absent.length > 0 ? `; ${result.absent.length} places` : ""}`);
    if (process.env["TS_REHEARSAL_TRACE"] !== undefined) console.log(`-- ${Math.round(performance.now() - begun)} ms\n${text}`);
    still = text === before ? still + 1 : 0;
    before = text;
    await delay(4_000);
    result = compare();
    took = performance.now() - begun;
  }
  log(`compared after ${seconds(took)}: ${summary(result)}`);
  const real = result.differences.filter((each) => !housekeeping.has(each.table));
  if (real.length > 0) problem(`${real.length} tables differ, as ${real[0]?.database} ${real[0]?.table} on ${real[0]?.server}`);
  for (const place of result.absent.slice(0, 5)) problem(`wrong place: ${place}`);
  const [bruno] = [stage.scene.customers[1]!];
  for (const server of servers) {
    let bad = 0;
    for (const [file, sha] of Object.entries(stage.scene.files)) {
      const [bucket = "", name = ""] = file.split("/");
      const answer = await stage.fleet.http(server).binary(`/projects/${bruno.project}/buckets/${bucket}/objects/${name}`, bruno.token);
      if (answer.status !== 200 || createHash("sha256").update(answer.bytes).digest("hex") !== sha) bad++;
    }
    if (bad > 0) problem(`${bad} files of the scene are missing or wrong on ${server}`);
    log(`files of the scene on ${server}: ${Object.keys(stage.scene.files).length - bad} of ${Object.keys(stage.scene.files).length} right`);
  }
}

async function crossWrites({ fleet, scene, expected }: Stage, servers: readonly string[], round: string): Promise<void> {
  const open: { readonly url: string; readonly token: string; readonly to: string; readonly text: string }[] = [];
  let [written, refused] = [0, 0];
  for (const [key, each] of Object.entries(scene.databases)) {
    const collection = each.kind.startsWith("tenant") ? "part_000" : "items";
    const url = `/projects/${each.project}/databases/${key.slice(29)}/collections/${collection}/documents`;
    for (const from of servers.filter((server) => expected(key, regionOf(server)))) {
      const id = `cross-${round}-${from}`;
      const answer = await fleet.http(from).post(url, each.kind.startsWith("tenant") ? { id, title: "cross" } : { id, n: 1 }, { token: each.token, timeoutMs: 20_000 }).catch((error: Error) => ({ status: 0, text: failure(error) }));
      if (answer.status !== 201) {
        refused++;
        console.log(`    WRITE REFUSED on ${from}: ${key.slice(29)} ${answer.status} ${answer.text.slice(0, 120)}`);
        continue;
      }
      written++;
      for (const to of servers) if (to !== from && expected(key, regionOf(to))) open.push({ url: `${url}/${id}`, token: each.token, to, text: `${key.slice(29)} (${each.kind}) from ${from} to ${to}` });
    }
  }
  const begun = performance.now();
  let left = open;
  while (left.length > 0 && performance.now() - begun < 40_000) {
    const answers = await Promise.all(left.map((each) => fleet.http(each.to).get(each.url, { token: each.token }).then((answer) => answer.status, () => 0)));
    left = left.filter((_, i) => answers[i] !== 200);
    if (left.length > 0) await delay(500);
  }
  log(`one write in every database on every server: ${written} confirmed, ${refused} refused, ${open.length - left.length} of ${open.length} arrivals within ${seconds(performance.now() - begun)}`);
  for (const each of left.slice(0, 20)) problem(`a write did not arrive: ${each.text}`);
}

const catchUp = async (stage: Stage, servers: readonly string[], limit: number): Promise<void> => {
  const done = await settled(stage.fleet, servers, limit).catch((error: Error) => error);
  if (!(done instanceof Error)) return log(`caught up ${seconds(done)} after that`);
  log(`caught up NOT COMPLETELY: ${done.message.slice(0, 700)}`);
  for (const server of servers) {
    const status = await stage.fleet.of(server).internal.get("/internal/replication/status", { headers: stage.fleet.agent(server) }).then((each) => JSON.stringify((each.body as JsonObject | undefined)?.["convergence"]), failure);
    console.log(`    STATE ${server} ${String(status).slice(0, 1_500)}`);
    for (const line of stage.fleet.node(server).logs.dump().split("\n").filter((each) => /"Category":"[^"]*(Replication|Files)/.test(each) || /"LogLevel":"(Error|Critical)"/.test(each)).slice(-30)) console.log(`    LOG ${server} ${/"Timestamp":"([^"]+)/.exec(line)?.[1] ?? ""} ${/"EventId":(\d+)/.exec(line)?.[1] ?? ""} ${/"Message":"(.{0,260})/.exec(line)?.[1] ?? line.slice(0, 260)}`);
  }
};

const tellLost = (from: string, lost: Lost, allowed = false): void => {
  if (!allowed && lost.documents.length + lost.messages + lost.files + lost.again > 0) problem(`${from} lacks ${lost.documents.length} documents, ${lost.messages} messages and ${lost.files} files, and has ${lost.again} finished messages again`);
  const ages = lost.documents.map((each) => each.ageMs).sort((a, b) => a - b);
  log(`on ${from}: ${lost.documents.length} of ${lost.checked} confirmed documents wrong or missing, ${lost.messages} of ${lost.messagesChecked} messages missing, ${lost.again} finished messages again, ${lost.files} of ${lost.filesChecked} files missing`);
  for (const note of lost.notes.slice(0, 6)) console.log(`    LOST ${note}`);
  if (ages.length > 0) {
    log(`    confirmed ${ages[0]} to ${ages.at(-1)} ms before, by ${JSON.stringify(Object.groupBy(lost.documents, (each) => `${each.server} ${each.database}`), (_key, value) => (Array.isArray(value) && typeof value[0] === "object" ? value.length : value))}`);
  }
};

async function join(stage: Stage, name: string, all: readonly string[], look = true): Promise<number> {
  const { fleet } = stage;
  if (!fleet.members.has(name)) await fleet.define(name);
  await fleet.list(all);
  const customer = look ? watchCustomer(stage, name) : undefined;
  const begun = performance.now();
  fleet.start(name);
  let waiting = true;
  const progress = (async () => {
    for (let round = 1; waiting; round++) {
      await delay(1_000);
      if (!waiting || round % 20 !== 0) continue;
      const answer = await fleet.http(name).get("/ready").then((each) => each.text, failure);
      const status = await fleet.of(name).internal.get("/internal/replication/status", { headers: fleet.agent(name) }).then((each) => JSON.stringify((each.body as JsonObject | undefined)?.["convergence"] ?? each.text.slice(0, 300)), failure);
      const open = unread(fleet, all).filter((line) => line.startsWith(`${name} `));
      const copies = path.join(fleet.data(name), "replication", "unfinished-copies.db");
      const unfinished = fs.existsSync(copies) ? readRows(copies, "SELECT * FROM unfinished") : [];
      const held = databaseFiles(fleet.data(name));
      const large = [...held].find(([key]) => key.endsWith("_large"))?.[1];
      const copied = large === undefined ? "no file" : JSON.stringify(readRows(large, "SELECT (SELECT COUNT(*) FROM col_items) AS documents, (SELECT MAX(last_seq) FROM _ts_peer_cursors) AS readTo"));
      console.log(`    after ${round} s: unfinished copies ${JSON.stringify(unfinished).slice(0, 400)}; large: ${copied.slice(0, 160)}`);
      console.log(`    after ${round} s: ${answer.slice(0, 160)}\n      ${status.slice(0, 900)}\n      ${open.length} logs open: ${open.slice(0, 5).join("; ")}`);
    }
  })();
  const patience = Number(process.env["TS_REHEARSAL_RESTART"] ?? 0) * 1_000;
  for (let restarts = 1; patience > 0 && restarts <= 6; restarts++) {
    if (await fleet.node(name).waitReady(patience).then(() => true, () => false)) break;
    log(`${name} was not ready within ${seconds(patience)} and is started again, number ${restarts}`);
    await fleet.stopNode(name);
    fleet.start(name);
  }
  await fleet.node(name).waitReady(Number(process.env["TS_REHEARSAL_PATIENCE"] ?? 900_000)).finally(() => { waiting = false; });
  await progress;
  const ready = performance.now() - begun;
  log(`${name} is ready after ${seconds(ready)}${ready > 180_000 ? "  LONGER THAN THE 180 S THAT THE ORCHESTRATOR WAITS" : ""}`);
  const open = unread(fleet, all).filter((line) => line.startsWith(`${name} `));
  const missing = Object.keys(stage.scene.databases).filter((key) => stage.expected(key, regionOf(name)) && !databaseFiles(fleet.data(name)).has(key));
  log(`at that moment: ${missing.length} databases not there yet, ${open.length} logs not read to the end${open.length > 0 ? `, as ${open.slice(0, 3).join("; ")}` : ""}`);
  if (customer !== undefined) {
    await sweep(stage, name);
    await delay(3_000);
    for (const line of await customer.stop()) console.log(`    ${line}`);
  }
  return ready;
}

async function retire(stage: Stage, name: string, limit = 180_000): Promise<boolean> {
  const { fleet } = stage;
  const headers = fleet.agent(name);
  const begun = performance.now();
  expectJson(await fleet.of(name).internal.post("/internal/replication/retire", {}, { headers }), 200, "retire");
  let report: JsonObject = {};
  const done = await until("handover", limit, async () => {
    report = expectJson(await fleet.of(name).internal.get("/internal/replication/handoff", { headers }), 200, "handover");
    if (report["complete"] !== true) throw new Error("not complete");
    return true;
  }, 500).catch(() => false);
  log(`${name} ${done ? "handed everything over" : "DID NOT hand everything over"} in ${seconds(performance.now() - begun)}${done ? "" : `: ${JSON.stringify({ ...report, databases: report["databases"] }).slice(0, 700)}`}`);
  return done;
}

const tests: Record<string, () => Promise<void>> = {
  join: () => onStage("join", ["gru-1", "fra-1", "sjc-1"], async (stage) => {
    const all = ["gru-1", "fra-1", "sjc-1", "gru-3"];
    await join(stage, "gru-3", all);
    await catchUp(stage, all, 40_000);
    await same(stage, all, "gru-1");
    await crossWrites(stage, all, "1");
  }),
  busy: () => onStage("busy", ["gru-1", "fra-1", "sjc-1"], async (stage) => {
    const { fleet } = stage;
    const all = ["gru-1", "fra-1", "sjc-1", "gru-3"];
    const load = new Load(fleet, stage.scene);
    load.start(["gru-1", "fra-1", "sjc-1"]);
    await delay(3_000);
    await fleet.define("gru-3");
    await fleet.list(all);
    fleet.start("gru-3");
    await until("the first files of the new server", 60_000, () => {
      if (fs.globSync("dbs/**/*.db", { cwd: fleet.data("gru-3") }).length < 6) throw new Error("not yet");
    }, 50);
    await fleet.node("gru-3").kill();
    log("the new server was killed while it copied");
    await join(stage, "gru-3", all);
    await delay(4_000);
    await load.stop();
    log(`load: ${load.documents.size} documents, ${load.messages.size} messages, ${load.files.size} files confirmed; not confirmed ${JSON.stringify(load.errors)}`);
    await catchUp(stage, all, 90_000);
    await delay(4_000);
    await same(stage, all, "gru-1");
    for (const server of all) tellLost(server, await load.lost(server, Date.now()));
    await crossWrites(stage, all, "1");
    log(`webhooks sent twice: ${[...stage.hooks.values()].filter((count) => count > 1).length} of ${stage.hooks.size}`);
  }),
  stopfiles: () => onStage("stopfiles", ["gru-1", "gru-2", "fra-1", "sjc-1"], (stage) => stopWithUploads(stage, "fra-1")),
  late: () => onStage("late", ["gru-1", "gru-2", "sjc-1"], (stage) => lateFiles(stage, "fra-2")),
  freeze: () => onStage("freeze", ["gru-1", "gru-2", "fra-1", "sjc-1"], async (stage) => {
    const { fleet } = stage;
    const all = [...fleet.listed];
    const load = new Load(fleet, stage.scene);
    load.start(all);
    await delay(6_000);
    for (const server of ["sjc-1", "gru-2"]) {
      process.kill(fleet.node(server).pid ?? 0, "SIGSTOP");
      log(`${server} is frozen`);
      await delay(45_000);
      process.kill(fleet.node(server).pid ?? 0, "SIGCONT");
      log(`${server} goes on`);
      await delay(10_000);
    }
    await load.stop();
    const ended = performance.now();
    log("the load ends");
    for (let open = 1; open > 0 && performance.now() - ended < 900_000; ) {
      const lost = await Promise.all(all.map(async (server) => ({ server, lost: await load.lost(server, Date.now()) })));
      open = lost.reduce((sum, each) => sum + each.lost.documents.length + each.lost.messages + each.lost.files, 0);
      log(`${seconds(performance.now() - ended)} later: ${lost.map((each) => `${each.server} lacks ${each.lost.documents.length} documents, ${each.lost.messages} messages, ${each.lost.files} files`).join("; ")}`);
      if (open > 0) await delay(10_000);
    }
  }),
  killnear: () => onStage("killnear", ["gru-1", "gru-2", "fra-1", "sjc-1"], (stage) => losses(stage, "gru-2", "kill")),
  killfar: () => onStage("killfar", ["gru-1", "gru-2", "fra-1", "sjc-1"], (stage) => losses(stage, "fra-1", "kill")),
  stopfar: () => onStage("stopfar", ["gru-1", "gru-2", "fra-1", "sjc-1"], (stage) => losses(stage, "fra-1", "stop")),
  replace: () => onStage("replace", ["gru-1", "gru-2", "fra-1", "sjc-1"], (stage) => leave(stage, "gru-2", "gru-3", "retire first")),
  replaceregion: () => onStage("replaceregion", ["gru-1", "fra-1", "sjc-1"], (stage) => leave(stage, "fra-1", "fra-2", "new first")),
  replacealone: () => onStage("replacealone", ["gru-1", "gru-2", "fra-1", "sjc-1"], (stage) => leave(stage, "fra-1", "fra-2", "retire first")),
  replacestop: () => onStage("replacestop", ["gru-1", "gru-2", "fra-1", "sjc-1"], (stage) => leave(stage, "fra-1", "fra-2", "only stop")),
  crash: () => onStage("crash", ["gru-1", "gru-2", "fra-1", "sjc-1"], (stage) => leave(stage, "gru-2", "gru-3", "kill")),
  crashregion: () => onStage("crashregion", ["gru-1", "gru-2", "fra-1", "sjc-1"], (stage) => leave(stage, "fra-1", "fra-2", "kill")),
};

async function losses(stage: Stage, victim: string, how: "kill" | "stop"): Promise<void> {
  const { fleet } = stage;
  const load = new Load(fleet, stage.scene);
  load.start([victim], 5);
  load.start([victim], 5);
  await delay(12_000);
  const ended = Date.now();
  if (how === "kill") await fleet.node(victim).kill();
  else await fleet.stopNode(victim);
  load.pause(victim);
  await load.stop();
  const at = how === "kill" ? ended : Date.now();
  await delay(8_000);
  const rest = fleet.listed.filter((name) => name !== victim);
  log(`${victim} ${how === "kill" ? "killed" : "stopped"} with ${load.documents.size} documents, ${load.messages.size} messages and ${load.files.size} files confirmed in 12 s`);
  for (const server of rest) tellLost(server, await load.lost(server, at), how === "kill");
}

async function leave(stage: Stage, old: string, fresh: string, how: "retire first" | "new first" | "only stop" | "kill"): Promise<void> {
  const { fleet } = stage;
  const before = [...fleet.listed];
  const load = new Load(fleet, stage.scene);
  load.start(before);
  await delay(6_000);
  if (how === "new first") await join(stage, fresh, [...before, fresh]);
  let handed = true;
  if (how === "retire first" || how === "new first") {
    load.pause(old);
    if (!(await retire(stage, old, 90_000))) {
      load.hold(true);
      log("the others stop writing, to see whether the handover ends then");
      handed = await retire(stage, old, 90_000);
      load.hold(false);
    }
  }
  const ended = Date.now();
  if (how === "kill") await fleet.node(old).kill();
  else log(`${old} stopped in ${seconds(await fleet.stopNode(old))}`);
  load.pause(old);
  if (how === "kill") log(`${old} was killed under writes`);
  const rest = before.filter((name) => name !== old);
  const all = [...rest, fresh];
  await delay(1_500);
  if (how === "new first") await fleet.list(all);
  else await join(stage, fresh, all);
  await delay(5_000);
  await load.stop();
  log(`load: ${load.documents.size} documents, ${load.messages.size} messages, ${load.files.size} files confirmed; not confirmed ${JSON.stringify(load.errors)}`);
  await catchUp(stage, all, 60_000);
  await delay(4_000);
  await same(stage, all, rest[0] ?? fresh, 900_000);
  for (const server of all) tellLost(server, await load.lost(server, ended), how === "kill" || how === "only stop" || !handed);
  await crossWrites(stage, all, "1");
  const queues = await Promise.all(all.map(async (server) => {
    const answer = await fleet.http(server).post(`/projects/${stage.scene.customers[1]!.project}/databases/all4/queues/flow/send`, { body: { after: server } }, { token: stage.scene.customers[1]!.token });
    return `${server} ${answer.status}`;
  }));
  log(`a message sent on each server afterwards: ${queues.join(", ")}; webhooks sent twice ${[...stage.hooks.values()].filter((count) => count > 1).length} of ${stage.hooks.size}`);
}

async function stopWithUploads(stage: Stage, victim: string): Promise<void> {
  const { fleet, scene } = stage;
  const customer = scene.customers[1]!;
  const rest = fleet.listed.filter((name) => name !== victim);
  for (let round = 1; round <= 4; round++) {
    const stored = new Map<string, number>();
    let running = true;
    const url = `/projects/${customer.project}/buckets/photos/objects`;
    const loops = Array.from({ length: 6 }, async (_, worker) => {
      for (let i = 0; running; i++) {
        const name = `stop-${round}-${worker}-${i}.bin`;
        const answer = await fleet.http(victim).send("PUT", `${url}/${name}`, { token: customer.token, body: randomBytes(20_000) }).catch(() => undefined);
        if (answer !== undefined && answer.status < 300) stored.set(name, Date.now());
        else if (answer === undefined) return;
      }
    });
    await delay(4_000);
    const begun = Date.now();
    const took = await fleet.stopNode(victim);
    running = false;
    await Promise.all(loops);
    await delay(6_000);
    for (const server of rest) {
      const missing: number[] = [];
      const names = [...stored];
      for (let i = 0; i < names.length; i += 24) {
        await Promise.all(names.slice(i, i + 24).map(async ([name, at]) => {
          if ((await fleet.http(server).binary(`${url}/${name}`, customer.token).catch(() => undefined))?.status !== 200) missing.push(at - begun);
        }));
      }
      missing.sort((a, b) => a - b);
      log(`round ${round}: ${victim} stopped in ${seconds(took)}; ${missing.length} of ${stored.size} confirmed files are not on ${server}${missing.length > 0 ? `, stored ${missing[0]} to ${missing.at(-1)} ms after the stop began` : ""}`);
      if (missing.length > 0) problem(`${missing.length} confirmed files are only on the stopped ${victim}, seen from ${server}`);
    }
    fleet.start(victim);
    await fleet.node(victim).waitReady(180_000);
    await settled(fleet, fleet.listed, 120_000);
    await delay(3_000);
    let back = 0;
    for (const name of stored.keys()) if ((await fleet.http(rest[0]!).binary(`${url}/${name}`, customer.token)).status === 200) back++;
    log(`round ${round}: after the next start of ${victim} ${back} of ${stored.size} files are on ${rest[0]}`);
  }
}

async function lateFiles(stage: Stage, fresh: string): Promise<void> {
  const { fleet, scene } = stage;
  const customer = scene.customers[1]!;
  const old = [...fleet.listed];
  const url = `/projects/${customer.project}/buckets/papers/objects`;
  const source = old[0]!;
  const readers = old.slice(1);
  const load = new Load(fleet, scene);
  let phase = "before the new server";
  let running = true;
  const worst = new Map<string, number>();
  const probes = (async () => {
    const open: Promise<void>[] = [];
    for (let i = 0; running; i++) {
      const name = `late-${i}.bin`;
      const answer = await fleet.http(source).send("PUT", `${url}/${name}`, { token: customer.token, body: randomBytes(2_000) }).catch(() => undefined);
      const at = Date.now();
      const during = phase;
      if (answer !== undefined && answer.status < 300) {
        for (const reader of readers) {
          open.push((async () => {
            while (Date.now() - at < 900_000 && (await fleet.http(reader).binary(`${url}/${name}`, customer.token).catch(() => undefined))?.status !== 200) await delay(500);
            const waited = Date.now() - at;
            const key = `${reader}, ${during}`;
            worst.set(key, Math.max(worst.get(key) ?? 0, waited));
            if (waited > 10_000) log(`a file stored on ${source} came to ${reader} after ${seconds(waited)}`);
          })());
        }
      }
      await delay(2_000);
    }
    await Promise.all(open);
  })();
  const watch = (async () => {
    while (running) {
      const lines = unread(fleet, [...fleet.listed]).filter((line) => line.includes(" of large on ") || line.includes(" of files on "));
      if (lines.length > 0) console.log(`    ${new Date().toISOString().slice(11, 19)} ${lines.join("; ")}`);
      await delay(5_000);
    }
  })();
  load.start(old);
  await delay(15_000);
  phase = "while the new server copies";
  await join(stage, fresh, [...old, fresh], false);
  phase = "after the new server is ready";
  await delay(60_000);
  await load.stop();
  phase = "after the load";
  log(`load: ${load.documents.size} documents, ${load.messages.size} messages, ${load.files.size} files confirmed; not confirmed ${JSON.stringify(load.errors)}`);
  const ended = performance.now();
  let [before, since] = ["", performance.now()];
  for (let open = 1; open > 0 && performance.now() - since < 120_000; ) {
    const lost = await Promise.all(old.map(async (server) => ({ server, lost: await load.lost(server, Date.now()) })));
    open = lost.reduce((sum, each) => sum + each.lost.documents.length + each.lost.messages + each.lost.files, 0);
    log(`${seconds(performance.now() - ended)} after the load: ${lost.map((each) => `${each.server} lacks ${each.lost.documents.length} documents, ${each.lost.messages} messages, ${each.lost.files} files`).join("; ")}`);
    const now = lost.map((each) => `${each.lost.documents.length} ${each.lost.messages} ${each.lost.files}`).join();
    if (now !== before) [before, since] = [now, performance.now()];
    if (open > 0) await delay(5_000);
    if (open > 0 && performance.now() - since >= 120_000) for (const each of lost) tellLost(each.server, each.lost);
  }
  await delay(20_000);
  running = false;
  await Promise.all([probes, watch]);
  for (const [key, ms] of [...worst].sort()) {
    log(`longest wait for a file on ${key}: ${seconds(ms)}`);
    if (ms > 30_000) problem(`a file needed ${seconds(ms)} to reach ${key}`);
  }
}

const about: Readonly<Record<string, string>> = {
  join: "an empty server joins three others",
  busy: "the same under writes, and the new server is killed once while it copies",
  late: "how long files and documents need between the old servers while a new one joins under writes",
  replace: "gru-2 retires, then gru-3 comes, under writes",
  replaceregion: "fra-2 comes, then fra-1 retires, under writes",
  replacealone: "fra-1 retires as the only server of its region; what lives only there is lost, and the retirement must say so",
  replacestop: "fra-1 only stops and never comes back; what lives only there is lost",
  crash: "gru-2 is killed under writes and gru-3 takes its place",
  crashregion: "fra-1 is killed under writes and fra-2 takes its place; what lives only there is lost",
  killnear: "what a crash of gru-2 loses, without a new server",
  killfar: "what a crash of fra-1 loses, without a new server",
  stopfar: "a plain stop of fra-1 loses nothing",
  stopfiles: "a plain stop of fra-1 during uploads loses no confirmed file, four times",
  freeze: "two servers freeze for 45 s each and catch up",
};

export function help(): void {
  console.log("bun e2e/rehearsal/run.ts <command>\n\n  build           makes the scene once, about 5 minutes; every test starts from a copy of it\n  compare [folder] [servers]   compares the saved scene or the servers of a run\n  all             runs every test, about 2 hours");
  for (const [name, text] of Object.entries(about)) console.log(`  ${name.padEnd(15)} ${text}`);
  console.log("\n  TS_SERVER_BIN            the server to test\n  TS_NATS_BIN              nats-server, when it is not in PATH\n  TS_REHEARSAL_ROOT        folder for the scene and the runs, 15 GB, default .cache/rehearsal\n  TS_REHEARSAL_MEMORY      memory limit of each server, default 2048M\n  TS_REHEARSAL_CPU         processor limit of each server, as 100% for one core\n  TS_REHEARSAL_PACE        pause between two writes of one writer in ms, default 150\n  TS_REHEARSAL_RESTART     seconds after which a new server that is not ready is started again, as the orchestrator does\n  TS_REHEARSAL_SYSTEM_ROWS and TS_REHEARSAL_BIG_MB make a smaller scene");
}

export async function runTest(name: string): Promise<boolean> {
  const test = tests[name];
  if (test === undefined) throw new Error(`unknown test ${name}; the tests are ${Object.keys(tests).join(", ")}`);
  if (!fs.existsSync(path.join(snapshotDir, "scene.json"))) throw new Error("there is no scene yet: bun e2e/rehearsal/run.ts build");
  problems.length = 0;
  console.log(`${name}: ${about[name] ?? ""}`);
  await test().catch((error: unknown) => problem(error instanceof Error ? error.message.slice(0, 600) : String(error)));
  log(problems.length === 0 ? `${name}: no problem` : `${name}: ${problems.length} problems`);
  return problems.length === 0;
}

export const testNames = (): string[] => Object.keys(tests);
