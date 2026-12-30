import { transactionCosts } from "./lib/transaction-cost.ts";
import { randomBytes } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { spawnSync } from "node:child_process";
import { parseArgs } from "node:util";
import { Api } from "./lib/client.ts";
import { coldReadCosts } from "./lib/cold-read-cost.ts";
import { loads } from "./lib/loads.ts";
import { measure, median, type Result } from "./lib/measure.ts";
import { freePorts, ServerNode } from "./lib/node.ts";
import { readCosts, warmReadCosts, warmSignedReadCosts, warmVectorCosts } from "./lib/read-cost.ts";
import { billing, seedData, type Seed } from "./lib/seed.ts";
import { consolePages, firstRequests, idle, liveFanout, readsBesideScans, replicatedReads, type Idle } from "./lib/special.ts";

const root = import.meta.dirname;

const { values } = parseArgs({
  options: {
    server: { type: "string", multiple: true, default: [] },
    probe: { type: "string", default: path.join(root, "probe", "bin", "Release", "net11.0", "BenchProbe.dll") },
    cache: { type: "string", default: path.join(root, ".cache") },
    nodes: { type: "string", default: "1" },
    only: { type: "string", default: "" },
    rounds: { type: "string", default: "1" },
    scale: { type: "string", default: "1" },
    cores: { type: "string", default: "0,2,4,6;1,3,5,7" },
    out: { type: "string", default: "" },
    "seed-only": { type: "boolean", default: false },
  },
  strict: true,
});

type Extra = { readonly startMs: number; readonly startInstructions: number; readonly startCpuMs: number; readonly liveHeap: number; readonly resident: number; readonly idle: Idle | undefined };
type Round = { readonly server: string; readonly nodes: number; readonly results: readonly Result[]; readonly extra: Extra };
type Cluster = { readonly nodes: readonly ServerNode[]; readonly work: string };

const nodeCount = Number(values.nodes);
const names = ["gru-1", "fra-1"].slice(0, nodeCount);
const only = values.only.split(",").filter((name) => name.length > 0);
const originRun = only.some(name => name === "read_cost" || name.startsWith("read_cost_"));
const cdnRun = only.some(name => name === "cdn_fill" || name.startsWith("cdn_fill_"));
if (originRun && cdnRun) throw new Error("Run read_cost and cdn_fill separately so each starts with an empty response cache");
const coldRun = only.includes("cold_read_cost");
const warmVectors = only.includes("warm_search_vector");
const warmSigned = only.includes("warm_signed_read_cost");
const warmRun = only.includes("warm_read_cost") || warmVectors || warmSigned;
if ((coldRun || warmRun) && (nodeCount !== 1 || only.length !== 1)) throw new Error("Run each warm or cold read workload alone on one local node");
const scale = Number(values.scale);
if ((originRun || cdnRun || coldRun || warmRun) && (!Number.isFinite(scale) || scale <= 0)) throw new Error("Use a positive --scale");
const wants = (...keys: readonly string[]): boolean => only.length === 0 || only.some((name) => keys.some((key) => key === name || key.startsWith(`${name}_`)));

const parseServer = (value: string): { readonly label: string; readonly binary: string } => {
  const at = value.indexOf("=");
  if (at < 1) {
    throw new Error("--server takes label=path-to-TerraScale.Server");
  }
  return { label: value.slice(0, at), binary: path.resolve(value.slice(at + 1)) };
};

async function cluster(binary: string, work: string, extra: Readonly<Record<string, string>>): Promise<Cluster> {
  const ports = await freePorts(nodeCount * 2);
  const env: Record<string, string> = {
    TS_MASTER_KEY_FILE: path.join(work, "master_key"),
    TS_S3_LOCAL_DIR: path.join(work, "s3"),
    TS_SMTP_CAPTURE_DIR: path.join(work, "mail"),
    TS_STRIPE_WEBHOOK_SECRET: billing.webhookSecret,
    TS_STRIPE_PRICE_PRO: billing.proPrice,
    TS_STRIPE_WEBHOOK_RATE_LIMIT_PER_MINUTE: "100000",
    TS_OIDC_ISSUER: "https://bench.terrascale.local",
    ...extra,
  };
  if (nodeCount > 1) {
    const peers = path.join(work, "peers.json");
    fs.writeFileSync(peers, JSON.stringify(names.map((name, index) => ({
      nodeId: name,
      region: name.slice(0, 3),
      host: "127.0.0.1",
      quicPort: 8443,
      internalHttpPort: ports[nodeCount + index],
    }))));
    Object.assign(env, { TS_PEER_SECRET_FILE: path.join(work, "peer_secret"), TS_INTERNAL_BIND: "127.0.0.1", TS_PEERS_FILE: peers });
  }
  const cores = values.cores.split(";");
  const nodes = names.map((name, index) => new ServerNode({
    name,
    region: name.slice(0, 3),
    binary,
    probe: path.resolve(values.probe),
    cores: cores[index % cores.length] ?? "0",
    dataDir: path.join(work, name),
    workDir: work,
    env: nodeCount > 1 ? { ...env, TS_INTERNAL_PORT: String(ports[nodeCount + index]) } : env,
  }, ports[index] ?? 0));
  return { nodes, work };
}

const startAll = async (current: Cluster): Promise<number[]> => Promise.all(current.nodes.map((node) => node.start()));
const stopAll = async (current: Cluster): Promise<void> => {
  await Promise.all(current.nodes.map((node) => node.stop()));
};

async function converge(current: Cluster, seed: Seed): Promise<void> {
  const target = current.nodes[1];
  if (target === undefined) {
    return;
  }
  const api = new Api(target.url, seed.token);
  const deadline = Date.now() + 300_000;
  const counts: readonly (readonly [string, number])[] = [["shop/collections/articles", 20_000], ["shop/collections/events", 30_000], ["shop/collections/embeddings", 4_000], ["tenant_000059/collections/table_1", 100]];
  for (const [collection, expected] of counts) {
    for (;;) {
      const reply = await api.send({ method: "GET", path: `/projects/${seed.projectId}/databases/${collection}/count` });
      if (reply.status === 200 && (JSON.parse(reply.body.toString("utf8")) as { count?: number }).count === expected) {
        break;
      }
      if (Date.now() > deadline) {
        throw new Error(`${collection} did not reach the second node: ${reply.status} ${reply.body.toString("utf8", 0, 200)}`);
      }
      await Bun.sleep(250);
    }
  }
  api.close();
}

async function ensureSeed(binary: string): Promise<string> {
  const directory = path.resolve(values.cache, `seed-${nodeCount}`);
  if (fs.existsSync(path.join(directory, "seed.json"))) {
    return directory;
  }
  fs.rmSync(directory, { recursive: true, force: true });
  for (const name of [...names, "s3", "mail"]) {
    fs.mkdirSync(path.join(directory, name), { recursive: true });
  }
  for (const name of ["master_key", "peer_secret"]) {
    fs.writeFileSync(path.join(directory, name), `${randomBytes(24).toString("hex")}\n`, { mode: 0o600 });
  }
  const current = await cluster(binary, directory, {});
  try {
    await startAll(current);
    const started = performance.now();
    const seed = await seedData((current.nodes[0] as ServerNode).url);
    await converge(current, seed);
    await stopAll(current);
    fs.writeFileSync(path.join(directory, "seed.json"), JSON.stringify(seed));
    console.log(`seeded ${nodeCount} node(s) in ${((performance.now() - started) / 1_000).toFixed(1)}s`);
  } catch (error) {
    console.error(current.nodes.map((node) => node.log()).join("\n"));
    await stopAll(current);
    throw error;
  }
  return directory;
}

async function startRound(label: string, binary: string, seedDirectory: string) {
  const work = fs.mkdtempSync(path.join(os.tmpdir(), "ts-server-bench-"));
  let started: Cluster | undefined;
  const cleanup = async () => {
    if (started !== undefined) await stopAll(started);
    fs.rmSync(work, { recursive: true, force: true });
  };
  try {
    const copy = spawnSync("cp", ["-a", "--reflink=auto", `${seedDirectory}/.`, work]);
    if (copy.status !== 0) throw copy.error ?? new Error(copy.stderr.toString());
    const seed = JSON.parse(fs.readFileSync(path.join(work, "seed.json"), "utf8")) as Seed;
    const current = await cluster(binary, work, cdnRun || warmSigned ? { TS_EDGE_READ_SIGNING_KEY: randomBytes(32).toString("hex") } : {});
    started = current;
    const node = current.nodes[0]!;
    const [startMs] = await startAll(current);
    const booted = await node.snapshot();
    const stats = async (idle: Idle | undefined): Promise<Extra> => ({
      startMs: startMs ?? 0,
      startInstructions: booted.instructions,
      startCpuMs: booted.userMs + booted.systemMs,
      liveHeap: (await node.snapshot(true)).heap,
      resident: node.residentBytes(),
      idle,
    });
    return { label, current, node, seed, stats, cleanup };
  } catch (error) {
    await cleanup();
    throw error;
  }
}

async function round(label: string, binary: string, seedDirectory: string): Promise<Round> {
  const { current, node, seed, stats, cleanup } = await startRound(label, binary, seedDirectory);
  const results: Result[] = [];
  const report = (result: Result): void => {
    results.push(result);
    console.log(`  ${label.padEnd(10)} ${result.name.padEnd(30)} p50 ${result.p50Ms.toFixed(3).padStart(9)}ms  p99 ${result.p99Ms.toFixed(3).padStart(9)}ms  ${result.instructions.toFixed(0).padStart(12)} instr  ${result.cpuUs.toFixed(0).padStart(8)}us cpu  ${(result.allocated / 1_024).toFixed(1).padStart(9)}KB  gc ${result.pauseMsPerSecond.toFixed(1)}ms/s  jit ${result.jitted}  ${result.responseBytes === undefined ? "" : `${result.responseBytes.toFixed(0)} response B  `}${result.digest}`);
  };
  try {
    if (only.some(key => key === "transaction_cost" || key.startsWith("transaction_cost_"))) {
      for (const load of transactionCosts(seed, scale)) {
        if (wants(load.name)) report(await measure(node.url, current.nodes, load));
      }
    }
    if (originRun || cdnRun) {
      for (const load of await readCosts(node.url, seed, cdnRun, scale)) {
        if (wants(load.name)) report(await measure(node.url, current.nodes, load));
      }
    }
    if (coldRun) {
      for (const result of await coldReadCosts(node, seed, scale)) report(result);
    }
    if (wants("first_request")) {
      report(await firstRequests(node, seed));
    }
    const target = current.nodes[1];
    if (target !== undefined && wants("replicated")) {
      report(await replicatedReads(node, target, seed, Math.ceil(150 * scale)));
      report(await liveFanout(node.url, current.nodes, seed, 25, Math.ceil(100 * scale), target.url, "replicated_live_update"));
    }
    for (const load of loads(seed)) {
      if (wants(load.group, load.name)) {
        report(await measure(node.url, current.nodes, { ...load, warmup: Math.ceil(load.warmup * Math.min(1, scale)), operations: Math.ceil(load.operations * scale) }));
      }
    }
    if (wants("mixed")) {
      report(await readsBesideScans(node.url, current.nodes, seed, Math.ceil(6_000 * scale)));
    }
    if (wants("live")) {
      report(await liveFanout(node.url, current.nodes, seed, 25, Math.ceil(300 * scale)));
    }
    if (wants("console")) {
      for (const result of await consolePages(node.url, current.nodes, seed, Math.ceil(40 * scale))) {
        report(result);
      }
    }
    const settled = wants("idle") ? await idle(node, 12) : undefined;
    return { server: label, nodes: nodeCount, results, extra: await stats(settled) };
  } catch (error) {
    console.error(node.log());
    throw error;
  } finally {
    await cleanup();
  }
}

function printTable(all: readonly Round[], labels: readonly string[]): void {
  const scenarios = [...new Set(all.flatMap((entry) => entry.results.map((result) => result.name)))];
  const spread = (list: readonly number[], digits: number): string =>
    `${median(list).toFixed(digits)} [${Math.min(...list).toFixed(digits)}-${Math.max(...list).toFixed(digits)}]`;
  const pick = (label: string, name: string): Result[] => all.filter((entry) => entry.server === label).flatMap((entry) => entry.results.filter((result) => result.name === name));
  const metrics: readonly (readonly [string, (result: Result) => number, number])[] = [
    ["p50 ms", (result) => result.p50Ms, 3],
    ["p99 ms", (result) => result.p99Ms, 3],
    ["ops/core-s", (result) => result.perCoreSecond, 0],
    ["k instr/op", (result) => result.instructions / 1_000, 1],
    ["KB alloc/op", (result) => result.allocated / 1_024, 1],
    ["KB disk/op", (result) => result.diskBytes / 1_024, 1],
    ["gc ms/s", (result) => result.pauseMsPerSecond, 1],
  ];
  for (const name of scenarios) {
    console.log(`\n${name}`);
    for (const label of labels) {
      const found = pick(label, name);
      if (found.length > 0) {
        const response = found.flatMap(result => result.responseBytes === undefined ? [] : [result.responseBytes]);
        const opens = found.flatMap(result => result.snapshotOpens === undefined ? [] : [result.snapshotOpens]);
        const transfer = (response.length === 0 ? "" : ` | response B/op ${spread(response, 0)}`)
          + (opens.length === 0 ? "" : ` | snapshot opens ${spread(opens, 0)}`);
        console.log(`  ${label.padEnd(12)}${metrics.map(([title, value, digits]) => `${title} ${spread(found.map(value), digits)}`).join(" | ")}${transfer}${found[0]?.digest ? ` | ${[...new Set(found.map((result) => result.digest))].join(",")}` : ""}`);
      }
    }
  }
  console.log("\nprocess");
  for (const label of labels) {
    const extras = all.filter((entry) => entry.server === label).map((entry) => entry.extra);
    const settled = extras.flatMap((extra) => (extra.idle === undefined ? [] : [extra.idle]));
    console.log(`  ${label.padEnd(12)}start ms ${spread(extras.map((extra) => extra.startMs), 0)} | start Minstr ${spread(extras.map((extra) => extra.startInstructions / 1e6), 0)} | live heap MB ${spread(extras.map((extra) => extra.liveHeap / 1_048_576), 1)} | rss MB ${spread(extras.map((extra) => extra.resident / 1_048_576), 0)}${settled.length > 0 ? ` | idle Minstr/s ${spread(settled.map((entry) => entry.instructionsPerSecond / 1e6), 2)} | idle cpu ms/s ${spread(settled.map((entry) => entry.cpuMsPerSecond), 2)} | idle disk KB/s ${spread(settled.map((entry) => entry.diskPerSecond / 1_024), 1)}` : ""}`);
  }
}

const servers = values.server.map(parseServer);
const [first] = servers;
if (first === undefined) {
  throw new Error("pass at least one --server label=path-to-TerraScale.Server");
}
const seedDirectory = await ensureSeed(first.binary);
if (!values["seed-only"]) {
  const all: Round[] = [];
  if (warmRun) {
    const live: Awaited<ReturnType<typeof startRound>>[] = [];
    try {
      for (const { label, binary } of servers) live.push(await startRound(label, binary, seedDirectory));
      const runWarm = warmVectors ? warmVectorCosts : warmSigned ? warmSignedReadCosts : warmReadCosts;
      const samples = await runWarm(live, Number(values.rounds), scale);
      for (const [server, rounds] of samples) {
        const extra = await server.stats(undefined);
        for (const results of rounds) all.push({ server: server.label, nodes: nodeCount, results, extra });
      }
    } finally {
      await Promise.all(live.map(server => server.cleanup()));
    }
  } else {
    for (let number = 0; number < Number(values.rounds); number++) {
      const order = number % 2 === 0 ? servers : [...servers].reverse();
      for (const { label, binary } of order) {
        console.log(`round ${number + 1} ${label}`);
        all.push(await round(label, binary, seedDirectory));
      }
    }
  }
  printTable(all, servers.map((server) => server.label));
  if (values.out.length > 0) {
    fs.writeFileSync(values.out, `${JSON.stringify({ takenAt: new Date().toISOString(), cpu: os.cpus()[0]?.model, load: os.loadavg(), rounds: all }, null, 1)}\n`);
  }
  if (originRun || cdnRun || coldRun) {
    const digests = new Map<string, string>();
    for (const { results } of all) {
      for (const { name, digest } of results) {
        if (!/^(read_cost|cdn_fill|cold_read_cost)_/.test(name)) continue;
        if (digests.has(name) && digests.get(name) !== digest) throw new Error(`${name} returned different decoded responses`);
        digests.set(name, digest);
      }
    }
    if (digests.size === 0) throw new Error("No matching read workload");
  }
}
