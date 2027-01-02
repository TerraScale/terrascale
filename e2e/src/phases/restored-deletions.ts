import { randomBytes } from "node:crypto";
import fs from "node:fs";
import http from "node:http";
import type { AddressInfo } from "node:net";
import os from "node:os";
import path from "node:path";
import { DatabaseSync } from "node:sqlite";
import { gunzipSync } from "node:zlib";
import { equal, obj, ok, str, type JsonObject } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus, HttpClient, type HttpResponse } from "../http.ts";
import type { Step } from "../runner.ts";
import { reservePorts, resolveDotnetRoot, resolveServerBinary, serverLimits, startLimitMs } from "../server.ts";
import { upgradeToPro } from "./files-billing.ts";
import type { Link } from "./retired-backups.ts";

const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

const about = (request: http.IncomingMessage, body: Buffer): string => {
  const encoding = request.headers["content-encoding"] ?? "";
  return `${decodeURIComponent(request.url ?? "")} ${encoding === "gzip" ? gunzipSync(body).toString("utf8") : body.toString("utf8")}`;
};

const copiesSent: string[] = [];

async function openGate(target: number, closedFor: (text: string) => boolean, cutFor: (from: string, text: string) => boolean): Promise<Link> {
  const server = http.createServer((request, response) => {
    const chunks: Buffer[] = [];
    request.on("data", (chunk: Buffer) => chunks.push(chunk));
    request.on("end", () => {
      const body = Buffer.concat(chunks);
      const replication = (request.url ?? "").startsWith("/internal/replication/");
      if (replication && request.headers["content-encoding"] === "zstd") {
        response.writeHead(415).end();
        return;
      }
      if (cutFor(String(request.headers["x-terrascale-peer-node"]), about(request, body))) {
        request.socket.destroy();
        return;
      }
      if (replication && closedFor(about(request, body))) {
        response.writeHead(503).end();
        return;
      }
      if ((request.url ?? "").startsWith("/internal/replication/snapshot/")) copiesSent.push(decodeURIComponent(request.url ?? ""));
      const forwarded = http.request({ host: "127.0.0.1", port: target, method: request.method, path: request.url, headers: request.headers }, (answer) => {
        response.writeHead(answer.statusCode ?? 502, answer.headers);
        answer.pipe(response);
      });
      forwarded.on("error", () => response.destroy());
      forwarded.end(body);
    });
  });
  await new Promise<void>((resolve) => { server.listen(0, "127.0.0.1", resolve); });
  return { port: (server.address() as AddressInfo).port, close: () => { server.closeAllConnections(); server.close(); } };
}

type Cluster = {
  readonly nodes: readonly ClusterNode[];
  readonly clients: readonly HttpClient[];
  readonly token: string;
  readonly base: string;
  hold(on: boolean): void;
  withhold(name: string | undefined): void;
  cutAtFirstCopy(from: string, ms: number): () => number;
};

const names = ["gru-1", "gru-2", "gru-3"] as const;
const old = ["old1", "old2", "old3"];

async function withCluster(work: (cluster: Cluster) => Promise<void>): Promise<void> {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-restored-"));
  const nodes: ClusterNode[] = [];
  const links: Link[] = [];
  let held = false;
  let withheld: RegExp | undefined;
  let cut: { readonly from: string; readonly ms: number; since: number; refused: number } | undefined;
  const reservation = await reservePorts(names.length * 2);
  const ports = reservation.ports;
  try {
    const port = (index: number): number => {
      const found = ports[index];
      ok(found !== undefined, `reserved port ${index}`);
      return found;
    };
    const closed = (text: string): boolean => (held && /[=/"]_system["&/ ]/.test(text)) || withheld?.test(text) === true;
    const isCut = (from: string, text: string): boolean => {
      if (cut?.from !== from) return false;
      if (cut.since === 0 && /[=/"]p_[0-9A-Z]{26}_/.test(text)) cut.since = Date.now();
      if (cut.since === 0 || Date.now() - cut.since >= cut.ms) return false;
      cut.refused++;
      return true;
    };
    for (let i = 0; i < names.length; i++) links.push(await openGate(port(i * 2 + 1), closed, isCut));
    const shared = {
      TS_MASTER_KEY: randomBytes(24).toString("hex"),
      TS_PEER_SECRET: randomBytes(24).toString("hex"),
      TS_INTERNAL_BIND: "127.0.0.1",
      TS_REPLICATION_INTERVAL_MS: "250",
      TS_OPLOG_COMPRESSION: "zstd",
      TS_OIDC_ISSUER: "http://restored.test",
      TS_TENANCY_AUTHORITY_NODE: "gru-1",
      TS_AUTH_RATE_LIMIT_PER_MINUTE: "6000",
      TS_STRIPE_WEBHOOK_SECRET: serverLimits.stripeWebhookSecret,
      TS_STRIPE_PRICE_PRO: serverLimits.stripeProPriceId,
    };
    names.forEach((name, i) => {
      const dataDir = path.join(root, name);
      fs.mkdirSync(dataDir, { recursive: true });
      const peersFile = path.join(root, `${name}-peers.json`);
      fs.writeFileSync(peersFile, JSON.stringify(names.map((nodeId, k) => ({ nodeId, region: "gru", host: "127.0.0.1", internalHttpPort: k === i ? port(k * 2 + 1) : links[k]!.port }))));
      nodes.push(new ClusterNode(resolveServerBinary(), resolveDotnetRoot(), { name, region: "gru", port: port(i * 2), internalPort: port(i * 2 + 1), dataDir, env: { ...shared, TS_PEERS_FILE: peersFile, TS_INTERNAL_PORT: String(port(i * 2 + 1)) } }));
    });
    const clients = nodes.map((node) => new HttpClient(node.url));
    nodes.forEach((node) => node.start());
    await Promise.all(nodes.map((node) => node.waitReady(startLimitMs)));
    const registered = expectJson(await clients[0]!.post("/auth/register", { email: `restored-${randomBytes(4).toString("hex")}@example.com`, password: "correct-horse-battery-staple", name: "Restored" }), 201, "register");
    const token = str(registered["token"], "token");
    await upgradeToPro(clients[0]!, str(obj(registered["user"], "user")["id"], "user id"));
    const project = str(expectJson(await clients[0]!.post("/projects", { name: "restored" }, { token }), 201, "project")["id"], "project id");
    await work({ nodes, clients, token, base: `/projects/${project}/databases`, hold: (on) => { held = on; }, withhold: (name) => { withheld = name === undefined ? undefined : new RegExp(`_${name}(["&/? ]|$)`); }, cutAtFirstCopy: (from, ms) => {
      const begun = { from, ms, since: 0, refused: 0 };
      cut = begun;
      return () => begun.refused;
    } });
  } catch (error) {
    for (const node of nodes) console.log(`  --- log of ${node.spec.name} ---\n${node.logs.dump()}`);
    throw error;
  } finally {
    await Promise.all(nodes.map((node) => node.stop()));
    for (const link of links) link.close();
    await reservation.release();
    fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
}

async function patient(send: () => Promise<HttpResponse>, status: number, label: string): Promise<HttpResponse> {
  let answer = await send();
  for (const deadline = Date.now() + 30_000; [409, 503].includes(answer.status) && Date.now() < deadline; answer = await send()) await delay(200);
  expectStatus(answer, status, label);
  return answer;
}

async function make(c: Cluster, name: string, ids: readonly string[]): Promise<void> {
  const http = c.clients[0]!;
  await patient(() => http.post(c.base, { name }, { token: c.token }), 201, `create ${name}`);
  await patient(() => http.post(`${c.base}/${name}/collections`, { name: "items", mode: "Schemaless" }, { token: c.token }), 201, `${name}.items`);
  for (const id of ids) await patient(() => insert(c, 0, name, id), 201, `${id} in ${name}`);
}

const insert = (c: Cluster, server: number, name: string, id: string): Promise<HttpResponse> =>
  c.clients[server]!.post(`${c.base}/${name}/collections/items/documents`, { id, tag: id }, { token: c.token });

const remove = async (c: Cluster, name: string): Promise<void> => {
  await patient(() => c.clients[0]!.delete(`${c.base}/${name}`, { token: c.token }), 200, `delete ${name}`);
};

async function backUp(c: Cluster, server: number, name: string): Promise<string> {
  return str(expectJson(await patient(() => c.clients[server]!.post(`${c.base}/${name}/backups`, {}, { token: c.token }), 201, "a backup"), 201, "a backup")["id"], "backup id");
}

async function restore(c: Cluster, server: number, name: string, backup: string): Promise<void> {
  await patient(() => c.clients[server]!.post(`${c.base}/${name}/backups/${backup}/restore`, {}, { token: c.token }), 200, `restore ${name}`);
}

async function shown(c: Cluster, server: number, name: string): Promise<string> {
  const answer = await c.clients[server]!.get(`${c.base}/${name}/collections/items/export?format=ndjson`, { token: c.token });
  if (answer.status !== 200) return String(answer.status);
  return answer.text.split("\n").filter((line) => line.trim().length > 0).map((line) => String((JSON.parse(line) as JsonObject)["id"])).sort().join(",");
}

async function everywhere(c: Cluster, name: string, expected: readonly string[] | string, servers: readonly number[] = [0, 1, 2]): Promise<void> {
  const wanted = typeof expected === "string" ? expected : [...expected].sort().join(",");
  let last: string[] = [];
  let same = 0;
  for (const deadline = Date.now() + 60_000; Date.now() < deadline && same < 4; await delay(250)) {
    last = await Promise.all(servers.map((server) => shown(c, server, name).catch(String)));
    same = last.every((each) => each === wanted) ? same + 1 : 0;
  }
  if (same < 4) equal(last.map((each) => each.slice(0, 300)), servers.map(() => wanted.slice(0, 300)), `${name} on all servers`);
}

async function emptied(node: ClusterNode): Promise<void> {
  await node.stop();
  for (const file of fs.readdirSync(node.spec.dataDir)) fs.rmSync(path.join(node.spec.dataDir, file), { recursive: true, force: true });
}

async function restartAll(c: Cluster): Promise<void> {
  await Promise.all(c.nodes.map((node) => node.stop()));
  for (const node of c.nodes) node.start();
  await Promise.all(c.nodes.map((node) => node.waitReady(startLimitMs)));
}

async function restoredBefore(c: Cluster, server: number, name: string, times = 1): Promise<void> {
  await make(c, name, old);
  await everywhere(c, name, old);
  const backup = await backUp(c, server, name);
  for (let n = 0; n < times; n++) await restore(c, server, name, backup);
  await everywhere(c, name, old);
}

export async function restoredDeletionsPhase(_ctx: Context, step: Step): Promise<void> {
  await withCluster(async (c) => {
    await step("a database that was restored once, deleted and made again keeps its new content, also where the others hear of the deletion later", async () => {
      const quiet = ["quiet0", "quiet1"];
      for (const name of [...quiet, "late", "gone"]) await restoredBefore(c, 0, name);
      c.hold(true);
      for (const name of [...quiet, "late"]) {
        await remove(c, name);
        await make(c, name, ["new1"]);
      }
      await remove(c, "gone");
      equal((await insert(c, 1, "late", "late1")).status, 201, "a write at gru-2 after the deletion");
      for (let n = 0; n < 20; n++) {
        for (const name of [...quiet, "late"]) equal(await shown(c, 0, name), "new1", `${name} at gru-1 before the others know`);
        await delay(250);
      }
      for (const name of quiet) expectStatus(await insert(c, 0, name, "new2"), 201, "a write before the others know");
      c.hold(false);
      for (const name of quiet) await everywhere(c, name, ["new1", "new2"]);
      await everywhere(c, "gone", "404");
      await everywhere(c, "late", ["late1", "new1"]);
      await restartAll(c);
      for (const name of quiet) {
        expectStatus(await patient(() => insert(c, 1, name, "new3"), 201, "a write at gru-2"), 201, "a write at gru-2");
        await everywhere(c, name, ["new1", "new2", "new3"]);
      }
      await everywhere(c, "late", ["late1", "new1"]);
    });

    await step("a server with empty folders is ready although nobody can deliver one database, and serves the others", async () => {
      const third = c.nodes[2]!;
      await emptied(third);
      c.withhold("late");
      const began = Date.now();
      third.start();
      await third.waitReady(startLimitMs + 60_000);
      console.log(`      ready after ${Date.now() - began} ms without one database`);
      equal(await shown(c, 2, "late"), "503", "the database that nobody can deliver");
      await everywhere(c, "quiet1", ["new1", "new2", "new3"]);
      await patient(() => insert(c, 2, "quiet1", "new4"), 201, "a write at gru-3");
      await everywhere(c, "quiet1", ["new1", "new2", "new3", "new4"]);
      equal(await shown(c, 2, "late"), "503", "the database that still nobody can deliver");
      c.withhold(undefined);
      await everywhere(c, "late", ["late1", "new1"]);
    });

    await step("a server with empty folders that loses its connection for a moment while it copies is ready only when it has every database", async () => {
      const third = c.nodes[2]!;
      const copied = Array.from({ length: 12 }, (_, n) => `copied${n}`);
      for (const name of copied) await make(c, name, ["new1"]);
      for (const name of copied) await everywhere(c, name, ["new1"]);
      for (const ms of [1_000, 4_000]) {
        await emptied(third);
        const refused = c.cutAtFirstCopy("gru-3", ms);
        const began = Date.now();
        third.start();
        await third.waitReady(startLimitMs);
        const ready = Date.now() - began;
        const found = await Promise.all(copied.map((name) => shown(c, 2, name)));
        console.log(`      ready after ${ready} ms with the connection cut for ${ms} ms, ${refused()} requests lost`);
        ok(refused() > 0, "the connection was cut while the server copied");
        equal(found, copied.map(() => "new1"), "every database at the moment the server is ready");
      }
    });

    await step("a restore that is started after the deletion wins, also against an older copy that was restored more often", async () => {
      await restoredBefore(c, 1, "again", 3);
      await restoredBefore(c, 0, "plain");
      c.hold(true);
      for (const name of ["again", "plain"]) {
        await remove(c, name);
        await make(c, name, ["kept1", "kept2"]);
        const backup = await backUp(c, 0, name);
        expectStatus(await insert(c, 0, name, "dropped"), 201, "a write after the backup");
        await restore(c, 0, name, backup);
        expectStatus(await insert(c, 0, name, "after"), 201, "a write after the restore");
      }
      await delay(3_000);
      for (const name of ["again", "plain"]) equal(await shown(c, 0, name), "after,kept1,kept2", `${name} at gru-1`);
      c.hold(false);
      for (const name of ["again", "plain"]) await everywhere(c, name, ["after", "kept1", "kept2"]);
      const second = await backUp(c, 2, "again");
      expectStatus(await insert(c, 2, "again", "dropped2"), 201, "a write after the second backup");
      await everywhere(c, "again", ["after", "dropped2", "kept1", "kept2"]);
      await restore(c, 2, "again", second);
      await everywhere(c, "again", ["after", "kept1", "kept2"]);
      await restartAll(c);
      for (const name of ["again", "plain"]) await everywhere(c, name, ["after", "kept1", "kept2"]);
    });

    await step("a restore, a deletion and a new database while customers write: nothing confirmed in the new database is lost", async () => {
      for (const name of ["busy0", "busy1"]) {
        await restoredBefore(c, 0, name);
        const backup = await backUp(c, 0, name);
        let stop = false;
        const writers = [1, 2].map(async (server) => { for (let n = 0; !stop; n++) await insert(c, server, name, `w${server}x${n}`).catch(() => undefined); });
        await delay(300);
        await restore(c, 0, name, backup);
        const kept: string[] = [];
        for (let n = 0; n < 20; n++) if ((await insert(c, 0, name, `used${n}`)).status === 201) kept.push(`used${n}`);
        const used = await shown(c, 0, name);
        ok(kept.length > 0 && kept.every((id) => used.split(",").includes(id)), `writes after a restore in use: ${used.slice(0, 200)}`);
        await remove(c, name);
        await make(c, name, ["new1"]);
        const confirmed = ["new1"];
        for (let n = 0; n < 100; n++) if ((await insert(c, 0, name, `c${n}`)).status === 201) confirmed.push(`c${n}`);
        await delay(1_500);
        stop = true;
        await Promise.all(writers);
        await delay(5_000);
        const now = (await shown(c, 0, name)).split(",");
        equal(confirmed.filter((id) => !now.includes(id)), [], `confirmed writes at gru-1 in ${name}`);
        equal(now.filter((id) => old.includes(id) || id.startsWith("used")), [], `old documents in ${name}`);
      }
    });

    await step("a large database that was never restored: the empty one of the same name does not take the old copy either", async () => {
      await make(c, "large", []);
      const many = Array.from({ length: 700 }, (_, i) => `old-${i}`);
      const sent = await c.clients[0]!.post(`${c.base}/large/collections/items/bulk/insert`, { documents: many.map((id) => ({ id, tag: id })) }, { token: c.token });
      expectStatus(sent, 201, "old documents");
      await everywhere(c, "large", many);
      c.hold(true);
      await remove(c, "large");
      equal((await insert(c, 1, "large", "late1")).status, 201, "a write at gru-2 after the deletion");
      await patient(() => c.clients[0]!.post(c.base, { name: "large" }, { token: c.token }), 201, "create large");
      for (let n = 0; n < 20; n++) {
        ok(!(await shown(c, 0, "large")).includes("old-"), "no old document at gru-1");
        await delay(250);
      }
      await patient(() => c.clients[0]!.post(`${c.base}/large/collections`, { name: "items", mode: "Schemaless" }, { token: c.token }), 201, "large.items");
      await patient(() => insert(c, 0, "large", "new1"), 201, "new1");
      c.hold(false);
      await everywhere(c, "large", ["late1", "new1"]);
    });

    await step("a database that an earlier version already gave its old copy back: a server without a copy takes it after a minute", async () => {
      await restoredBefore(c, 1, "hit");
      await restoredBefore(c, 1, "onesided");
      const many = Array.from({ length: 700 }, (_, i) => `old-${i}`);
      await make(c, "hitlarge", []);
      expectStatus(await c.clients[0]!.post(`${c.base}/hitlarge/collections/items/bulk/insert`, { documents: many.map((id) => ({ id, tag: id })) }, { token: c.token }), 201, "old documents");
      await everywhere(c, "hitlarge", many);
      const filesOf = (node: ClusterNode): string[] => fs.readdirSync(path.join(node.spec.dataDir, "dbs"), { recursive: true }).map(String)
        .filter((file) => /_(hit|hitlarge|onesided)\.db(-wal|-shm)?$/.test(file)).map((file) => path.join(node.spec.dataDir, "dbs", file));
      const withIndex = <T,>(node: ClusterNode, work: (index: DatabaseSync) => T): T => {
        const index = new DatabaseSync(path.join(node.spec.dataDir, "replication", "change-index.db"));
        try {
          index.exec("PRAGMA busy_timeout = 5000;");
          return work(index);
        } finally {
          index.close();
        }
      };
      const stopped = async (work: () => void): Promise<void> => {
        await Promise.all(c.nodes.map((node) => node.stop()));
        work();
        for (const node of c.nodes) node.start();
        await Promise.all(c.nodes.map((node) => node.waitReady(startLimitMs)));
      };
      await stopped(() => { for (const node of c.nodes) for (const file of filesOf(node)) fs.copyFileSync(file, `${file}.kept`); });
      for (const name of ["hit", "hitlarge", "onesided"]) {
        await remove(c, name);
        await make(c, name, ["new1"]);
        await everywhere(c, name, ["new1"]);
      }
      await stopped(() => {
        for (const node of c.nodes) {
          const keepsNew = (file: string): boolean => file.includes("_onesided.") && node !== c.nodes[1];
          for (const file of filesOf(node)) if (!keepsNew(file)) fs.rmSync(file);
          for (const kept of fs.readdirSync(path.join(node.spec.dataDir, "dbs"), { recursive: true }).map(String).filter((file) => file.endsWith(".kept"))) {
            const from = path.join(node.spec.dataDir, "dbs", kept);
            if (keepsNew(kept)) fs.rmSync(from);
            else fs.renameSync(from, from.slice(0, -".kept".length));
          }
          withIndex(node, (index) => index.exec(`UPDATE index_rows SET restore_epoch = 1 WHERE db_key LIKE '%\\_hit' ESCAPE '\\'${node === c.nodes[1] ? " OR db_key LIKE '%\\_onesided' ESCAPE '\\'" : ""};`));
        }
      });
      for (const name of ["hit", "hitlarge"]) await patient(() => insert(c, 0, name, "later1"), 201, `${name} is in use`);
      await everywhere(c, "hit", [...old, "later1"]);
      await everywhere(c, "hitlarge", [...many, "later1"]);
      await everywhere(c, "onesided", ["new1"], [0, 2]);
      await everywhere(c, "onesided", old, [1]);
      for (const node of c.nodes.slice(0, 2)) {
        equal(withIndex(node, (index) => index.prepare("SELECT restore_epoch AS n FROM index_rows WHERE db_key LIKE '%\\_hit' ESCAPE '\\'").get()?.["n"]), 1, `${node.spec.name} tells the others that hit was restored`);
      }
      const third = c.nodes[2]!;
      await third.stop();
      copiesSent.length = 0;
      for (const file of fs.readdirSync(third.spec.dataDir)) fs.rmSync(path.join(third.spec.dataDir, file), { recursive: true, force: true });
      const began = Date.now();
      third.start();
      await third.waitReady(startLimitMs);
      console.log(`      the replaced server is ready after ${Date.now() - began} ms`);
      ok(Date.now() - began < 40_000, "databases that wait for a copy do not hold up the whole server");
      for (const [name, ids] of [["hit", old], ["hitlarge", many]] as const) {
        const wanted = [...ids, "later1"].sort().join(",");
        for (const deadline = Date.now() + 150_000; await shown(c, 2, name) !== wanted && Date.now() < deadline;) await delay(1_000);
        equal((await shown(c, 2, name)).slice(0, 200), wanted.slice(0, 200), `${name} at the server that was replaced`);
        await patient(() => insert(c, 2, name, "fromThird"), 201, `a write to ${name} at the server that was replaced`);
        await everywhere(c, name, [...ids, "later1", "fromThird"]);
      }
      for (const name of ["hit", "hitlarge"]) {
        const sent = copiesSent.filter((url) => url.includes(`_${name}`) && !url.includes(`_${name}large`)).length;
        console.log(`      whole copies of ${name} sent: ${sent}`);
        ok(sent > 0 && sent <= 16, `a refused copy is not sent again and again: ${sent}`);
      }
      await everywhere(c, "onesided", ["new1"], [0, 2]);
      await patient(() => insert(c, 2, "onesided", "fromThird"), 201, "a write to the right copy");
      await everywhere(c, "onesided", ["fromThird", "new1"], [0, 2]);
      ok(third.logs.dump().includes("every other server answered that it has no newer one"), "the log names it");
    });

    await step("while a server is down, one without a copy waits and does not take the old one, and everything else works there", async () => {
      const [first, , third] = c.nodes;
      ok(first !== undefined && third !== undefined, "three servers");
      await Promise.all([first.stop(), third.stop()]);
      for (const file of fs.readdirSync(third.spec.dataDir)) fs.rmSync(path.join(third.spec.dataDir, file), { recursive: true, force: true });
      const began = Date.now();
      third.start();
      await third.waitReady(startLimitMs);
      console.log(`      ready after ${Date.now() - began} ms while gru-1 is down`);
      ok(Date.now() - began < 40_000, "a database that waits does not hold up the whole server");
      await everywhere(c, "quiet0", ["new1", "new2", "new3"], [1, 2]);
      while (Date.now() - began < 85_000) {
        equal(await shown(c, 2, "onesided"), "503", "gru-3 waits for gru-1");
        await delay(1_000);
      }
      first.start();
      await first.waitReady(startLimitMs);
      await everywhere(c, "onesided", ["fromThird", "new1"], [0, 2]);
      await patient(() => insert(c, 2, "onesided", "afterWait"), 201, "a write after the wait");
      await everywhere(c, "onesided", ["afterWait", "fromThird", "new1"], [0, 2]);
    });

    await step("the server that restored it was away and writes its number down again: the new database stays in use", async () => {
      const third = c.nodes[2]!;
      await restoredBefore(c, 2, "holder");
      await third.stop();
      await remove(c, "holder");
      await make(c, "holder", ["new1"]);
      c.hold(true);
      third.start();
      await Promise.race([third.waitReady(startLimitMs).catch(() => undefined), delay(45_000)]);
      await delay(35_000);
      equal(await shown(c, 0, "holder"), "new1", "gru-1 while gru-3 does not know");
      c.hold(false);
      await third.waitReady(startLimitMs);
      await everywhere(c, "holder", ["new1"]);
      for (let server = 0; server < 3; server++) await patient(() => insert(c, server, "holder", `from${server}`), 201, `a write at gru-${server + 1}`);
      await everywhere(c, "holder", ["new1", "from0", "from1", "from2"]);
      await restartAll(c);
      await everywhere(c, "holder", ["new1", "from0", "from1", "from2"]);
    });
  });
}
