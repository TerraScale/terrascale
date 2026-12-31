import { randomBytes } from "node:crypto";
import fs from "node:fs";
import http from "node:http";
import type { AddressInfo } from "node:net";
import os from "node:os";
import path from "node:path";
import { arr, equal, num, obj, ok, str } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus, HttpClient } from "../http.ts";
import type { Step } from "../runner.ts";
import { reservePorts, resolveDotnetRoot, resolveServerBinary, serverLimits, startLimitMs } from "../server.ts";
import { upgradeToPro } from "./files-billing.ts";

const names = ["gru-1", "gru-2", "gru-3"] as const;
const busy = ["a", "b", "c", "d"] as const;
const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

export type Link = { readonly port: number; readonly close: () => void };

export async function openLink(target: number, holdsBack: (url: string) => boolean): Promise<Link> {
  const server = http.createServer((request, response) => {
    const url = request.url ?? "";
    if (holdsBack(url)) {
      request.resume();
      response.writeHead(503).end();
      return;
    }
    const forwarded = http.request({ host: "127.0.0.1", port: target, method: request.method, path: url, headers: request.headers }, (answer) => {
      response.writeHead(answer.statusCode ?? 502, answer.headers);
      answer.pipe(response);
    });
    forwarded.on("error", () => response.destroy());
    request.pipe(forwarded);
  });
  await new Promise<void>((resolve) => { server.listen(0, "127.0.0.1", resolve); });
  return { port: (server.address() as AddressInfo).port, close: () => { server.closeAllConnections(); server.close(); } };
}

export async function retiredBackupsPhase(_ctx: Context, step: Step): Promise<void> {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-retired-backups-"));
  const nodes: ClusterNode[] = [];
  const links: Link[] = [];
  try {
    await runRetiredBackups(root, nodes, links, step);
  } finally {
    await Promise.all(nodes.map((node) => node.stop()));
    for (const link of links) link.close();
    fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
}

async function runRetiredBackups(root: string, nodes: ClusterNode[], links: Link[], step: Step): Promise<void> {
  const { ports } = await reservePorts(names.length * 2);
  const port = (index: number): number => {
    const found = ports[index];
    ok(found !== undefined, `reserved port ${index}`);
    return found;
  };
  const held = new Set<string>();
  const carriesData = (url: string): boolean => /\/(push|pull|snapshot)/.test(url);
  const linkPorts = await Promise.all(names.map((_, from) => Promise.all(names.map(async (_, to) => {
    const link = await openLink(port(to * 2 + 1), (url) => held.has(`${from}>${to}`) && carriesData(url));
    links.push(link);
    return link.port;
  }))));
  const holdData = (a: number, b: number, on: boolean): void => {
    for (const way of [`${a}>${b}`, `${b}>${a}`]) on ? held.add(way) : held.delete(way);
  };
  const list = (reader: number, members: readonly number[]): string => {
    const file = path.join(root, `peers-${reader}.json`);
    fs.writeFileSync(`${file}.new`, JSON.stringify(members.map((i) => ({ nodeId: names[i], region: "gru", host: "127.0.0.1", internalHttpPort: i === reader ? port(i * 2 + 1) : linkPorts[reader]?.[i] }))));
    fs.renameSync(`${file}.new`, file);
    return file;
  };
  const peerSecret = randomBytes(24).toString("hex");
  const environment: Record<string, string> = {
    TS_MASTER_KEY: randomBytes(24).toString("hex"),
    TS_PEER_SECRET: peerSecret,
    TS_INTERNAL_BIND: "127.0.0.1",
    TS_REPLICATION_INTERVAL_MS: "250",
    TS_OIDC_ISSUER: "http://retired-backups.test",
    TS_AUTH_RATE_LIMIT_PER_MINUTE: "6000",
    TS_TENANCY_AUTHORITY_NODE: "gru-1",
    TS_CONTAINERS_AUTHORITY_NODE: "gru-1",
    TS_STRIPE_WEBHOOK_SECRET: serverLimits.stripeWebhookSecret,
    TS_STRIPE_PRICE_PRO: serverLimits.stripeProPriceId,
    TS_S3_LOCAL_DIR: path.join(root, "s3"),
    TS_BACKUPS_PACE_MS: "0",
  };
  const schedules = names.map(() => ({ TS_BACKUPS_SCHEDULE_ENABLED: "false" }));
  names.forEach((name, i) => {
    const dataDir = path.join(root, name);
    fs.mkdirSync(dataDir, { recursive: true });
    const env = Object.assign(schedules[i] ?? {}, environment, { TS_PEERS_FILE: list(i, [0, 1, 2]), TS_INTERNAL_PORT: String(port(i * 2 + 1)) });
    nodes.push(new ClusterNode(resolveServerBinary(), resolveDotnetRoot(), { name, region: "gru", port: port(i * 2), internalPort: port(i * 2 + 1), dataDir, env }));
  });
  const node = (index: number): ClusterNode => {
    const found = nodes[index];
    ok(found !== undefined, `server ${index}`);
    return found;
  };
  const at = (index: number): HttpClient => new HttpClient(node(index).url);
  const inside = (index: number): HttpClient => new HttpClient(node(index).internalUrl ?? "");
  const headers = { "x-terrascale-peer-secret": peerSecret, "x-terrascale-peer-node": "gru-1" };
  let token = "";
  let base = "";
  const until = async (label: string, limitMs: number, done: () => boolean | Promise<boolean>): Promise<void> => {
    const deadline = Date.now() + limitMs;
    while (!(await done())) {
      if (Date.now() > deadline) throw new Error(`${label}: not within ${limitMs} ms`);
      await delay(150);
    }
  };
  const write = async (index: number, name: string, id: string): Promise<void> => {
    expectStatus(await at(index).post(`${base}/${name}/collections/notes/documents`, { id }, { token }), 201, `${id} in ${name} on gru-${index + 1}`);
  };
  const has = async (index: number, name: string, id: string): Promise<boolean> => (await at(index).get(`${base}/${name}/collections/notes/documents/${id}`, { token })).status === 200;
  const behind = async (index: number, name: string): Promise<boolean> =>
    (await at(index).get(`${base}/${name}/collections/notes/documents?limit=1`, { token })).headers.get("x-terrascale-replication-status") === "behind";
  const marks = async (index: number, about: string): Promise<number> => {
    const status = expectJson(await inside(index).get("/internal/replication/status", { headers }), 200, "status");
    const walk = arr(obj(status["convergence"], "convergence")["walks"], "walks").map((item) => obj(item, "walk")).find((item) => item["node"] === about);
    return walk === undefined ? 0 : num(walk["behind"], "behind");
  };
  const saved = async (index: number, name: string): Promise<number> =>
    arr(expectJson(await at(index).get(`${base}/${name}/backups`, { token }), 200, `backups of ${name}`)["items"], "backups").filter((item) => obj(item, "backup")["status"] === "completed").length;
  const runBackups = async (index: number): Promise<string[]> => {
    await node(index).stop();
    Object.assign(schedules[index] ?? {}, { TS_BACKUPS_SCHEDULE_ENABLED: "true" });
    const from = node(index).logs.dump().length;
    node(index).start();
    await node(index).waitReady(startLimitMs);
    await until(`the scheduled backups of gru-${index + 1}`, 60_000, () => node(index).logs.dump().slice(from).includes("Scheduled backups finished"));
    return node(index).logs.dump().slice(from).split("\n").filter((line) => line.includes("Scheduled backup of"));
  };

  await step("three servers hold the same databases", async () => {
    nodes.forEach((each) => each.start());
    await Promise.all(nodes.map((each) => each.waitReady(startLimitMs)));
    const registered = expectJson(await at(0).post("/auth/register", { email: `retired-${randomBytes(4).toString("hex")}@example.com`, password: "correct-horse-battery-staple", name: "Retired" }), 201, "register");
    const session = str(registered["token"], "session");
    await upgradeToPro(at(0), str(obj(registered["user"], "user")["id"], "user id"));
    const project = `/projects/${str(expectJson(await at(0).post("/projects", { name: "retired" }, { token: session }), 201, "project")["id"], "project id")}`;
    token = str(expectJson(await at(0).post(`${project}/keys`, { name: "retired", scopes: ["read", "write", "admin"] }, { token: session }), 201, "key")["secret"], "key");
    base = `${project}/databases`;
    for (const name of [...busy, "only"]) {
      expectStatus(await at(0).post(base, { name }, { token }), 201, name);
      expectStatus(await at(0).post(`${base}/${name}/collections`, { name: "notes", mode: "Schemaless" }, { token }), 201, "collection");
      await write(0, name, "first");
    }
    for (const index of [1, 2]) for (const name of [...busy, "only"]) await until(`${name} on gru-${index + 1}`, 20_000, () => has(index, name, "first"));
  });

  await step("the others keep no mark for a retired server once they have everything it had, and keep it while something is missing", async () => {
    expectStatus(await inside(2).post("/internal/replication/retire", {}, { headers }), 200, "retire gru-3");
    await until("the handover", 40_000, async () => expectJson(await inside(2).get("/internal/replication/handoff", { headers }), 200, "handover")["complete"] === true);
    await delay(2_000);
    held.add("0>2");
    held.add("2>0");
    for (const name of busy) await write(1, name, "late");
    for (const name of busy) await until(`late in ${name} on gru-3`, 20_000, () => has(2, name, "late"));
    holdData(0, 1, true);
    await write(1, "only", "missing");
    await until("the missing write on gru-3", 20_000, () => has(2, "only", "missing"));
    await until("gru-1 knows what gru-3 has", 20_000, async () => (await marks(0, "gru-3")) === busy.length + 1);
    await node(2).stop();
    list(0, [0, 1]);
    list(1, [0, 1]);
    await delay(12_000);
    equal([await has(0, "only", "missing"), await behind(0, "only")], [false, true], "gru-1 lacks a write that the retired server had, and says so");
    ok((await marks(0, "gru-3")) > 0, "the mark stays while the write is missing");
    holdData(0, 1, false);
    await until("the marks for gru-3 end on gru-1", 30_000, async () => (await marks(0, "gru-3")) === 0);
    equal(await has(0, "only", "missing"), true, "the mark ended only with the missing write");
    for (const name of [...busy, "only"]) for (const index of [0, 1]) await until(`${name} on gru-${index + 1} is not behind`, 30_000, async () => !(await behind(index, name)));
  });

  await step("a server that crashed, or ended before its retirement was complete, keeps its mark", async () => {
    await until("gru-1 has caught up", 20_000, async () => (await marks(0, "gru-2")) === 0);
    holdData(0, 1, true);
    await write(1, "a", "lost");
    await until("gru-1 knows of the write", 20_000, async () => (await marks(0, "gru-2")) === 1);
    const leaves = async (how: string): Promise<void> => {
      await node(1).kill();
      list(0, [0]);
      await delay(12_000);
      equal([await has(0, "a", "lost"), await behind(0, "a"), await marks(0, "gru-2")], [false, true, 1], `gru-1 does not look complete after ${how}`);
    };
    await leaves("a crash");
    list(0, [0, 1]);
    node(1).start();
    await node(1).waitReady(startLimitMs);
    expectStatus(await inside(1).post("/internal/replication/retire", {}, { headers }), 200, "retire gru-2");
    await delay(3_000);
    equal(expectJson(await inside(1).get("/internal/replication/handoff", { headers }), 200, "handover")["complete"], false, "nobody has the write of gru-2");
    await leaves("a retirement that was not complete");
  });

  await step("every database gets its scheduled backup, with a warning only where something may be missing", async () => {
    const said = await runBackups(0);
    equal(await Promise.all([...busy, "only"].map((name) => saved(0, name))), [1, 1, 1, 1, 1], "backups of each database");
    ok(said.length === 1 && said[0]?.includes("gru-2") === true && said[0].includes("_a is made") && said[0].includes("may be missing"), `one warning, for the write of gru-2: ${said.join("\n")}`);
    equal(await behind(0, "a"), true, "reads still say that something may be missing");
  });
}
