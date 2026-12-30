import { randomBytes } from "node:crypto";
import fs from "node:fs";
import { DatabaseSync } from "node:sqlite";
import os from "node:os";
import path from "node:path";
import { equal, num, obj, ok, str } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus, HttpClient } from "../http.ts";
import type { Step } from "../runner.ts";
import { reservePorts, resolveDotnetRoot, resolveServerBinary, serverLimits, startLimitMs } from "../server.ts";
import { upgradeToPro } from "./files-billing.ts";
import { waitFor } from "./queue-replication.ts";

const databases = 40;
const damaged = "store0";
const halved = "store1";
const emptied = "store2";
const older = "store3";
const altered = 4;
const quiet = 20;
const forgetful = "store4";
const untouched = `store${databases - 1}`;
const reach = 60_000;

export async function startAfterKillPhase(_ctx: Context, step: Step): Promise<void> {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-start-after-kill-"));
  const reservation = await reservePorts(4);
  const nodes: ClusterNode[] = [];
  try {
    await run(root, reservation.ports, nodes, step);
  } finally {
    await Promise.all(nodes.map((node) => node.stop()));
    await reservation.release();
    fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
}

async function run(root: string, ports: readonly number[], nodes: ClusterNode[], step: Step): Promise<void> {
  const [p1, i1, p2, i2] = ports;
  ok(p1 !== undefined && i1 !== undefined && p2 !== undefined && i2 !== undefined, "four reserved ports");
  const peersFile = path.join(root, "peers.json");
  fs.writeFileSync(peersFile, JSON.stringify([i1, i2].map((port, i) => ({ nodeId: `gru-${i + 1}`, region: "gru", host: "127.0.0.1", internalHttpPort: port }))));
  const mail = path.join(root, "mail");
  fs.mkdirSync(mail);
  const peerSecret = randomBytes(24).toString("hex");
  const env = {
    TS_MASTER_KEY: randomBytes(24).toString("hex"),
    TS_PEER_SECRET: peerSecret,
    TS_INTERNAL_BIND: "127.0.0.1",
    TS_PEERS_FILE: peersFile,
    TS_OIDC_ISSUER: "http://start-after-kill.test",
    TS_AUTH_RATE_LIMIT_PER_MINUTE: "6000",
    TS_TENANCY_AUTHORITY_NODE: "gru-1",
    TS_SMTP_CAPTURE_DIR: mail,
    TS_STRIPE_WEBHOOK_SECRET: serverLimits.stripeWebhookSecret,
    TS_STRIPE_PRICE_PRO: serverLimits.stripeProPriceId,
  };
  const make = (name: string, port: number, internalPort: number): ClusterNode => {
    const dataDir = path.join(root, name);
    fs.mkdirSync(dataDir, { recursive: true });
    const node = new ClusterNode(resolveServerBinary(), resolveDotnetRoot(), { name, region: "gru", port, internalPort, dataDir, env: { ...env, TS_INTERNAL_PORT: String(internalPort) } });
    nodes.push(node);
    return node;
  };
  const [first, second] = [make("gru-1", p1, i1), make("gru-2", p2, i2)];
  const [h1, h2] = [new HttpClient(first.url), new HttpClient(second.url)];
  const internal = new HttpClient(`http://127.0.0.1:${i2}`);
  const names = Array.from({ length: databases }, (_, i) => `store${i}`);
  const healthy = names.slice(altered);
  const busy = healthy.filter((name) => name !== forgetful).slice(0, databases - altered - 1 - quiet);
  let token = "";
  let base = "";
  const documents = (name: string): string => `${base}/${name}/collections/notes/documents`;
  const arrives = async (http: HttpClient, name: string, id: string): Promise<void> => {
    await waitFor(`${id} of ${name} on ${http === h1 ? "gru-1" : "gru-2"}`, reach, async () => {
      equal((await http.get(`${documents(name)}/${id}`, { token })).status, 200, `${id} of ${name}`);
    });
  };
  const filesOf = (node: string): string[] =>
    fs.readdirSync(path.join(root, node, "dbs"), { recursive: true }).map(String).filter((file) => file.endsWith(".db") && path.basename(file).startsWith("p_"));
  const readNumber = (node: string, file: string, sql: string, ...values: string[]): number => {
    const db = new DatabaseSync(path.join(root, node, "dbs", file));
    try {
      return Number(db.prepare(sql).get(...values)?.["n"] ?? 0);
    } finally {
      db.close();
    }
  };
  const fileOf = async (name: string): Promise<string> => {
    const found = filesOf("gru-2").find((file) => readNumber("gru-2", file, "SELECT count(*) AS n FROM _ts_oplog WHERE doc_id = ?", `mark-${name}`) === 1);
    ok(found !== undefined, `a file of ${name}`);
    return path.join(root, "gru-2", "dbs", found);
  };
  const confirmed: [string, string][] = [];
  const doubtful = new Map<string, string>();
  const beforeOwnWrites = path.join(root, "before-own-writes.db");

  await step("a server is killed while it takes writes of many databases", async () => {
    first.start();
    second.start();
    await Promise.all([first.waitReady(startLimitMs), second.waitReady(startLimitMs)]);
    const registered = expectJson(await h1.post("/auth/register", { email: `start-${randomBytes(4).toString("hex")}@example.com`, password: "correct-horse-battery-staple", name: "Start" }), 201, "register");
    token = str(registered["token"], "token");
    expectJson(await h1.post("/projects", { name: "first" }, { token }), 201, "first project");
    await upgradeToPro(h1, str(obj(registered["user"], "user")["id"], "user id"));
    base = `/projects/${str(expectJson(await h1.post("/projects", { name: "start" }, { token }), 201, "project")["id"], "project id")}/databases`;
    await Promise.all([0, 1, 2, 3].map(async (lane) => {
      for (const name of names.filter((_, i) => i % 4 === lane)) {
        expectJson(await h1.post(base, { name }, { token }), 201, name);
        expectJson(await h1.post(`${base}/${name}/collections`, { name: "notes", mode: "Schemaless" }, { token }), 201, `collection of ${name}`);
        expectJson(await h1.post(documents(name), { id: `mark-${name}` }, { token }), 201, `document of ${name}`);
        await arrives(h2, name, `mark-${name}`);
      }
    }));
    for (const name of [damaged, halved, emptied, older, forgetful]) doubtful.set(name, await waitFor(`the file of ${name}`, reach, () => fileOf(name)));
    await waitFor("both servers have noted that they hold everything of the other", reach, () => {
      for (const file of filesOf("gru-2")) {
        for (const [node, peer] of [["gru-1", "gru-2"], ["gru-2", "gru-1"]] as const) {
          const last = readNumber(peer, file, "SELECT max(seq) AS n FROM _ts_oplog");
          const noted = readNumber(node, file, "SELECT last_seq AS n FROM _ts_peer_cursors WHERE peer_node = ?", peer);
          ok(noted >= last, `${node} noted ${noted} of ${last} in ${file}`);
        }
      }
      return Promise.resolve();
    });
    let writing = true;
    const writers = [0, 1, 2, 3].map(async (lane) => {
      for (let n = lane; writing; n += 4) {
        const name = busy[n % busy.length] ?? "";
        const sent = await h2.post(documents(name), { id: `w${n}` }, { token }).catch(() => undefined);
        if (sent?.status === 201) confirmed.push([name, `w${n}`]);
      }
    });
    const settled = new DatabaseSync(doubtful.get(forgetful) ?? "");
    settled.exec("PRAGMA wal_checkpoint(TRUNCATE);");
    fs.copyFileSync(doubtful.get(forgetful) ?? "", beforeOwnWrites);
    settled.close();
    for (const index of [0, 1, 2]) {
      expectJson(await h2.post(documents(forgetful), { id: `own-${index}` }, { token }), 201, `own write ${index}`);
      await arrives(h1, forgetful, `own-${index}`);
    }
    await waitFor("writes to every healthy database", reach, () => {
      ok(confirmed.length >= busy.length * 3, `${confirmed.length} writes`);
      return Promise.resolve();
    });
    await second.kill();
    writing = false;
    await Promise.all(writers);
    ok(fs.readdirSync(path.join(root, "gru-2", "dbs"), { recursive: true }).map(String).filter((file) => file.endsWith(".db-wal")).length > busy.length, "the kill leaves changes that are not in the main files yet");
  });

  await step("only doubtful files are opened completely, and a server that lost its own last writes gets them back even when it is started twice", async () => {
    const forgotten = doubtful.get(forgetful);
    ok(forgotten !== undefined, "the file that loses its last changes");
    doubtful.delete(forgetful);
    for (const suffix of ["-wal", "-shm"]) fs.rmSync(forgotten + suffix, { force: true });
    fs.copyFileSync(beforeOwnWrites, forgotten);
    for (const [name, file] of doubtful) {
      const db = new DatabaseSync(file);
      if (name === older) db.exec("PRAGMA user_version = 1; DROP TABLE _ts_local_consumers;");
      db.exec("PRAGMA wal_checkpoint(TRUNCATE);");
      db.close();
      for (const suffix of ["-wal", "-shm"]) fs.rmSync(file + suffix, { force: true });
      if (name === damaged) {
        const handle = fs.openSync(file, "r+");
        fs.writeSync(handle, randomBytes(4096), 0, 4096, 0);
        fs.closeSync(handle);
      }
      if (name === halved) fs.truncateSync(file, Math.floor(fs.statSync(file).size / 8192) * 4096);
      if (name === emptied) fs.truncateSync(file, 0);
    }
    const missed = [older, emptied, ...healthy.slice(0, 5)];
    for (const name of missed) expectJson(await h1.post(documents(name), { id: "while-away" }, { token }), 201, `write to ${name} while gru-2 is away`);
    second.start();
    await second.waitReady(startLimitMs);
    const report = expectJson(await internal.get("/internal/metrics", { headers: { "x-terrascale-peer-secret": peerSecret } }), 200, "metrics");
    const open = num(obj(report["engine"], "engine")["openDatabases"], "openDatabases");
    ok(open < databases - quiet / 2, `${open} of ${databases} databases are open when the server is ready, ${quiet} of them did not change`);
    const rebuilt = [...second.logs.dump().matchAll(/rebuilt from local state: (\d[^"\\]*)/g)].at(-1)?.[1] ?? "";
    ok(rebuilt.includes(` ${altered / 2} unreadable`) && rebuilt.includes(` ${altered} opened completely`), `the doubtful files are opened completely: ${rebuilt}`);
    await second.stop();
    second.start();
    await second.waitReady(startLimitMs);
    for (const name of missed) await arrives(h2, name, "while-away");
    for (const index of [0, 1, 2]) await arrives(h2, forgetful, `own-${index}`);
    await arrives(h2, emptied, `mark-${emptied}`);
    await arrives(h2, older, `mark-${older}`);
  });

  await step("no confirmed write is missing on either server, and both servers go on exchanging writes", async () => {
    for (const [name, id] of confirmed) {
      await arrives(h1, name, id);
      await arrives(h2, name, id);
    }
    for (const name of healthy.filter((each) => each !== untouched)) {
      expectStatus(await h2.post(documents(name), { id: "after-start" }, { token }), 201, `write to ${name} after the start`);
      await arrives(h1, name, "after-start");
    }
    equal(second.exited, undefined, "the server goes on");
  });

  await step("a lost mark that a database was used is set again at the start after a kill, without opening the database", async () => {
    await second.kill();
    const system = fs.readdirSync(path.join(root, "gru-2", "dbs"), { recursive: true }).map(String).find((file) => path.basename(file) === "_system.db");
    ok(system !== undefined, "the system database of gru-2");
    const useOf = (change: string): unknown => {
      const db = new DatabaseSync(path.join(root, "gru-2", "dbs", system));
      try {
        db.exec(change);
        return db.prepare("SELECT f_use_state AS state FROM col_databases WHERE f_name = ?").get(untouched)?.["state"];
      } finally {
        db.close();
      }
    };
    equal(useOf(`UPDATE col_databases SET f_use_state = 'unused' WHERE f_name = '${untouched}'`), "unused", "the mark is lost");
    second.start();
    await second.waitReady(startLimitMs);
    await waitFor("the mark is set again", 15_000, () => {
      equal(useOf("PRAGMA busy_timeout = 5000"), "used", `the mark of ${untouched}`);
      return Promise.resolve();
    });
  });
}
