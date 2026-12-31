import { randomBytes } from "node:crypto";
import fs from "node:fs";
import http from "node:http";
import type { AddressInfo } from "node:net";
import os from "node:os";
import path from "node:path";
import { DatabaseSync } from "node:sqlite";
import { arr, equal, obj, ok, str } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { expectJson, HttpClient, type HttpResponse } from "../http.ts";
import type { Step } from "../runner.ts";
import { reservePorts, resolveDotnetRoot, resolveServerBinary, serverLimits, startLimitMs } from "../server.ts";
import { upgradeToPro } from "./files-billing.ts";
import { directoryOf } from "./tenant-lifecycle.ts";

const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

const places = ["fra-1", "gru-1", "sjc-1"] as const;

class Gateway {
  readonly blocked = new Set<string>();
  readonly held = new Set<string>();
  readonly #server: http.Server;

  private constructor(server: http.Server) {
    this.#server = server;
  }

  static async start(target: number): Promise<{ gateway: Gateway; port: number }> {
    const server = http.createServer((request, response) => {
      const url = request.url ?? "";
      const refused = gateway.blocked.size > 0
        && (url.includes("/push") || url.includes("/pull/batch") || [...gateway.blocked].some((name) => url.includes(name) && !url.includes("/index")));
      if (refused) {
        request.resume();
        response.writeHead(409).end();
        return;
      }
      const forward = (): void => {
        if (!url.includes("/index") && [...gateway.held].some((name) => url.includes(name))) {
          setTimeout(forward, 100);
          return;
        }
        const forwarded = http.request({ host: "127.0.0.1", port: target, method: request.method, path: url, headers: request.headers }, (answer) => {
          response.writeHead(answer.statusCode ?? 502, answer.headers);
          answer.pipe(response);
        });
        forwarded.on("error", () => response.destroy());
        request.pipe(forwarded);
      };
      forward();
    });
    const gateway = new Gateway(server);
    await new Promise<void>((resolve) => { server.listen(0, "127.0.0.1", resolve); });
    return { gateway, port: (server.address() as AddressInfo).port };
  }

  close(): void {
    this.#server.closeAllConnections();
    this.#server.close();
  }
}

export async function backupCoveragePhase(_ctx: Context, step: Step): Promise<void> {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-backup-coverage-"));
  const nodes: ClusterNode[] = [];
  const gateways: Gateway[] = [];
  try {
    await runBackupCoverage(root, nodes, gateways, step);
  } finally {
    await Promise.all(nodes.map((node) => node.stop()));
    gateways.forEach((gateway) => gateway.close());
    fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
}

async function runBackupCoverage(root: string, nodes: ClusterNode[], gateways: Gateway[], step: Step): Promise<void> {
  const { ports } = await reservePorts(places.length * 2);
  const port = (index: number): number => {
    const found = ports[index];
    ok(found !== undefined, `reserved port ${index}`);
    return found;
  };
  const started = await Promise.all(places.map((_, i) => Gateway.start(port(i * 2 + 1))));
  gateways.push(...started.map(({ gateway }) => gateway));
  const shared = {
    TS_MASTER_KEY: randomBytes(24).toString("hex"),
    TS_PEER_SECRET: randomBytes(24).toString("hex"),
    TS_INTERNAL_BIND: "127.0.0.1",
    TS_REPLICATION_INTERVAL_MS: "250",
    TS_OIDC_ISSUER: "http://backup-coverage.test",
    TS_AUTH_RATE_LIMIT_PER_MINUTE: "6000",
    TS_TENANCY_AUTHORITY_NODE: "gru-1",
    TS_STRIPE_WEBHOOK_SECRET: serverLimits.stripeWebhookSecret,
    TS_STRIPE_PRICE_PRO: serverLimits.stripeProPriceId,
    TS_BACKUPS_PACE_MS: "0",
  };
  const ownerSchedule = { TS_BACKUPS_SCHEDULE_ENABLED: "false" };
  const [owner, other, third] = places.map((name, i) => {
    const dataDir = path.join(root, name);
    fs.mkdirSync(dataDir, { recursive: true });
    const peersFile = path.join(root, `${name}-peers.json`);
    fs.writeFileSync(peersFile, JSON.stringify(places.map((nodeId, peer) => ({ nodeId, region: nodeId.slice(0, 3), host: "127.0.0.1", internalHttpPort: peer === i ? port(i * 2 + 1) : started[peer]?.port }))));
    const internalPort = port(i * 2 + 1);
    const env = Object.assign(i === 0 ? ownerSchedule : { TS_BACKUPS_SCHEDULE_ENABLED: "false" }, shared, { TS_PEERS_FILE: peersFile, TS_INTERNAL_PORT: String(internalPort) });
    const node = new ClusterNode(resolveServerBinary(), resolveDotnetRoot(), { name, region: name.slice(0, 3), port: port(i * 2), internalPort, dataDir, env });
    nodes.push(node);
    return node;
  });
  ok(owner !== undefined && other !== undefined && third !== undefined, "three servers");
  const atOwner = new HttpClient(owner.url);
  const atOther = new HttpClient(other.url);
  const atThird = new HttpClient(third.url);
  let token = "";
  let base = "";
  let unused = "";
  let untouched = "";
  let old = "";
  let kept = "";

  const filesOf = (node: ClusterNode, name: string): string[] =>
    fs.readdirSync(path.join(node.spec.dataDir, "dbs"), { recursive: true, encoding: "utf8" })
      .filter((file) => /\.db(-wal|-shm)?$/.test(file) && path.basename(file).includes(`_${name}.db`))
      .map((file) => path.join(node.spec.dataDir, "dbs", file));
  const loseFile = (node: ClusterNode, name: string): void => {
    const files = filesOf(node, name);
    ok(files.length > 0, `${name} has a file on ${node.spec.name}`);
    files.forEach((file) => fs.rmSync(file));
  };
  const system = (node: ClusterNode): string => path.join(node.spec.dataDir, "dbs", "_system.db");
  const markUse = (state: string | null, ...names: string[]): void => nodes.forEach((node) => {
    const db = new DatabaseSync(system(node));
    names.forEach((name) => equal(db.prepare("update col_databases set f_use_state = ? where f_name = ?").run(state, name).changes, 1, `${name} has a record on ${node.spec.name}`));
    db.close();
  });
  const useOf = (node: ClusterNode, name: string): unknown => {
    const db = new DatabaseSync(system(node), { readOnly: true });
    try {
      db.exec("pragma busy_timeout = 5000");
      return db.prepare("select f_use_state as state from col_databases where f_name = ?").get(name)?.["state"];
    } finally {
      db.close();
    }
  };
  const endCalmly = async (...ending: ClusterNode[]): Promise<void> => {
    await Promise.all(ending.map(async (node) => {
      if (node.pid === undefined) return;
      process.kill(node.pid, "SIGTERM");
      ok((await node.waitExit(30_000)) !== undefined, `${node.spec.name} stops`);
    }));
  };
  const linesAbout = (name: string): string[] => owner.logs.dump().split("\n").filter((line) => line.includes(name) && /backup|Data missing/i.test(line));
  const retried = async (send: () => Promise<HttpResponse>): Promise<HttpResponse> => {
    const deadline = Date.now() + 30_000;
    for (;;) {
      const answer = await send();
      if (answer.status !== 503 || !answer.text.includes("replication_catching_up") || Date.now() > deadline) return answer;
      await delay(150);
    }
  };
  const add = async (client: HttpClient, name: string, id: string): Promise<void> => {
    expectJson(await retried(() => client.post(`${base}/databases/${name}/collections/notes/documents`, { id, n: 1 }, { token })), 201, `write ${id} to ${name}`);
  };
  const fill = async (client: HttpClient, name: string): Promise<void> => {
    expectJson(await client.post(`${base}/databases`, { name }, { token }), 201, `create ${name}`);
    expectJson(await retried(() => client.post(`${base}/databases/${name}/collections`, { name: "notes", mode: "Schemaless" }, { token })), 201, `create ${name}.notes`);
    await add(client, name, "first");
  };
  const has = async (client: HttpClient, name: string, id: string): Promise<boolean> =>
    (await client.get(`${base}/databases/${name}/collections/notes/documents/${id}`, { token })).status === 200;
  const until = async (label: string, probe: () => boolean | Promise<boolean>, timeoutMs = 30_000): Promise<void> => {
    const deadline = Date.now() + timeoutMs;
    while (!(await probe())) {
      ok(Date.now() < deadline, `${label}\n${owner.logs.dump().split("\n").filter((line) => /backup|Data missing/i.test(line)).join("\n")}`);
      await delay(150);
    }
  };
  let copiedBeforeBackups = false;
  const runBackups = async (): Promise<void> => {
    const runs = (): number => owner.logs.dump().split("Scheduled backups finished").length;
    const before = runs();
    const enabledBefore = owner.logs.dump().split("Scheduled backups enabled").length;
    copiedBeforeBackups = false;
    ownerSchedule.TS_BACKUPS_SCHEDULE_ENABLED = "true";
    owner.start();
    await owner.waitReady(startLimitMs);
    await until("the scheduled backups run", () => {
      const started = owner.logs.dump().split("Scheduled backups enabled").length > enabledBefore;
      copiedBeforeBackups ||= !started && filesOf(owner, "elsewhere").length > 0;
      return runs() > before;
    }, 60_000);
  };
  const saved = async (name: string): Promise<number> => {
    const listed = expectJson(await atOwner.get(`${base}/databases/${name}/backups`, { token }), 200, `backups of ${name}`);
    return arr(listed["items"], "backups").filter((item, i) => obj(item, `backup ${i}`)["status"] === "completed").length;
  };
  const report = async (name: string): Promise<string> => {
    const lines = linesAbout(name);
    const said = lines.some((line) => line.includes("Data missing")) ? "error" : lines.some((line) => /not made yet|skipped/.test(line)) ? "warning" : "quiet";
    return `${await saved(name)} saved, ${said}`;
  };
  const expectReports = async (expected: Readonly<Record<string, string>>): Promise<void> => {
    const seen = Object.fromEntries(await Promise.all(Object.keys(expected).map(async (name) => [name, await report(name === "unused" ? unused : name === "untouched" ? untouched : name)] as const)));
    if (JSON.stringify(seen) !== JSON.stringify(expected)) {
      console.log(owner.logs.dump().split("\n").filter((line) => /"LogLevel":"(Warning|Error)"|backup/i.test(line)).join("\n"));
    }
    equal(seen, expected, "what the backup run did with each database");
  };

  await step("three servers hold databases in every state a backup can meet", async () => {
    nodes.forEach((node) => node.start());
    await Promise.all(nodes.map((node) => node.waitReady(startLimitMs)));
    const registered = expectJson(await atOwner.post("/auth/register", { email: `backup-${randomBytes(4).toString("hex")}@example.com`, password: "correct-horse-battery-staple", name: "Backup" }), 201, "register");
    const session = str(registered["token"], "session");
    await upgradeToPro(atOwner, str(obj(registered["user"], "user")["id"], "user id"));
    const project = str(expectJson(await atOwner.post("/projects", { name: "backup" }, { token: session }), 201, "create project")["id"], "project id");
    base = `/projects/${project}`;
    token = str(expectJson(await atOwner.post(`${base}/keys`, { name: "backup", scopes: ["read", "write", "admin"] }, { token: session }), 201, "create key")["secret"], "api key");
    await until("the key reaches every server", async () => (await atOther.get(`${base}/databases`, { token })).status === 200 && (await atThird.get(`${base}/databases`, { token })).status === 200);
    const template = { name: "tasks", version: 1, collections: [{ name: "notes", mode: "Schema", fields: [{ name: "n", type: "Text" }] }] };
    expectJson(await atOwner.post(`${base}/schema-templates`, template, { token }), 200, "publish template");
    const types = [
      { key: "club", label: "Club", databases: [{ name: "main", template: "tasks", version: 1 }] },
      { key: "team", label: "Team", databases: [{ name: "main" }] },
    ];
    expectJson(await atOwner.send("PUT", `${base}/tenancy`, { token, json: { personalDatabases: false, types } }), 200, "configure tenants");
    const tenant = str(expectJson(await atOwner.post(`${base}/tenants`, { type: "club", externalId: "club", displayName: "Club" }, { token }), 200, "create tenant")["id"], "tenant id");
    unused = str((await directoryOf(atOwner, project, tenant, token))[0]?.["name"], "tenant database");
    const team = str(expectJson(await atOwner.post(`${base}/tenants`, { type: "team", externalId: "team", displayName: "Team" }, { token }), 200, "create a tenant without a template")["id"], "tenant id");
    untouched = str((await directoryOf(atOwner, project, team, token))[0]?.["name"], "tenant database without a template");
    const filled = ["healthy", "elsewhere", "behind", "lost", "gone", "onlydown"];
    for (const name of filled) await fill(atOwner, name);
    for (const name of filled) await until(`${name} reaches every server`, async () => (await has(atOther, name, "first")) && (await has(atThird, name, "first")));
    equal(nodes.flatMap((node) => [...filesOf(node, unused), ...filesOf(node, untouched)]).length, 0, "the unused databases have no file");
    expectJson(await atThird.post(`${base}/databases`, { name: "fresh" }, { token }), 201, "create fresh");
    expectJson(await atThird.post(`${base}/databases/fresh/backups`, {}, { token }), 201, "back up fresh");
    kept = str(expectJson(await atOwner.post(`${base}/databases/gone/backups`, {}, { token }), 201, "back up gone")["id"], "backup id");
  });

  await step("each database is saved, named as missing, or passed over in silence when it was never used", async () => {
    await Promise.all(nodes.map((node) => node.stop()));
    loseFile(owner, "elsewhere");
    nodes.forEach((node) => ["lost", "gone"].forEach((name) => loseFile(node, name)));
    nodes.flatMap((node) => filesOf(node, "fresh")).forEach((file) => fs.rmSync(file));
    other.start();
    third.start();
    await Promise.all([other.waitReady(startLimitMs), third.waitReady(startLimitMs)]);
    expectJson(await atOther.post(`${base}/databases`, { name: "newcomer" }, { token }), 201, "create newcomer");
    await add(atOther, "behind", "second");
    gateways.forEach((gateway) => {
      gateway.blocked.add("behind");
      gateway.held.add("elsewhere");
    });
    const running = runBackups();
    await Promise.race([running, until("the databases that are here are saved", () => owner.logs.dump().includes("_newcomer completed"), 60_000 + startLimitMs)]);
    gateways.forEach((gateway) => gateway.held.clear());
    await running;
    await expectReports({ unused: "0 saved, quiet", untouched: "0 saved, quiet", fresh: "1 saved, quiet", healthy: "1 saved, quiet", elsewhere: "1 saved, quiet", newcomer: "1 saved, quiet", behind: "0 saved, warning", lost: "0 saved, error" });
    const order = ["newcomer", "elsewhere"].map((name) => owner.logs.dump().indexOf(`_${name} completed`));
    ok(copiedBeforeBackups || (order[0] ?? 0) < (order[1] ?? 0), "databases that are here are saved before one that has to be copied first");
    ok(await has(atOwner, "elsewhere", "first"), "the copy fetched for the backup holds the data");
  });

  await step("a database that caught up is saved, and one whose other servers are down is never taken for an empty one", async () => {
    gateways.forEach((gateway) => gateway.blocked.clear());
    await until("the owner catches up", async () => {
      const result = await atOwner.get(`${base}/databases/behind/collections/notes/documents/second`, { token });
      return result.status === 200 && result.headers.get("X-TerraScale-Replication-Status") !== "behind";
    });
    await endCalmly(owner);
    await endCalmly(other, third);
    loseFile(owner, "onlydown");
    const before = linesAbout(unused).length;
    await runBackups();
    await expectReports({ behind: "1 saved, warning", onlydown: "1 saved, warning" });
    equal(linesAbout(unused).length, before + 1, "an unused database is reported while a server cannot be asked");
  });

  await step("a database whose file is lost is copied from another server, never made anew as an empty one, and comes back from its backup", async () => {
    await endCalmly(owner);
    loseFile(owner, "healthy");
    await Promise.all([owner, other, third].map(async (node) => {
      node.start();
      await node.waitReady(startLimitMs);
    }));
    equal((await retried(() => atOwner.get(`${base}/databases/healthy/collections/notes/documents/first`, { token }))).status, 200, "the lost file is copied from another server for the reader");
    for (const client of [atOwner, atOther]) {
      for (const name of ["lost", "gone"]) {
        const route = `${base}/databases/${name}/collections`;
        const answers = [
          await retried(() => client.get(`${route}/notes/documents/first`, { token })),
          await client.post(route, { name: "notes", mode: "Schemaless" }, { token }),
        ];
        for (const answer of answers) equal([answer.status, answer.text.includes("database_data_missing")], [503, true], `${name} is reported as missing: ${answer.text}`);
      }
    }
    equal(nodes.flatMap((node) => [...filesOf(node, "lost"), ...filesOf(node, "gone")]).length, 0, "no empty file takes the place of a lost one");
    expectJson(await retried(() => atOther.get(`${base}/databases/fresh/collections`, { token })), 200, "a database without data whose server is gone is made again");
    expectJson(await retried(() => atOther.post(`${base}/databases/${untouched}/collections`, { name: "notes", mode: "Schemaless" }, { token })), 201, "a database that was never used is made on its first write");
    equal(await saved("gone"), 1, "the earlier backup is kept");
    expectJson(await atOwner.post(`${base}/databases/gone/backups/${kept}/restore`, {}, { token }), 200, "restore gone");
    await until("the restored data reaches every server", async () => (await has(atOwner, "gone", "first")) && (await has(atOther, "gone", "first")) && (await has(atThird, "gone", "first")));
  });

  await step("a stop writes the marks of used databases that still wait, and a lost mark is set again when the database is opened or saved", async () => {
    const quick = Array.from({ length: 10 }, (_, i) => `quick${i}`);
    for (const name of [...quick, "opened", "stored", "hushed"]) expectJson(await atOwner.post(`${base}/databases`, { name }, { token }), 201, `create ${name}`);
    const team = str(expectJson(await atOwner.post(`${base}/tenants`, { type: "team", externalId: "second", displayName: "Second" }, { token }), 200, "create a second tenant")["id"], "tenant id");
    const project = base.split("/")[2] ?? "";
    old = str((await directoryOf(atOwner, project, team, token))[0]?.["name"], "tenant database of an older version");
    for (const name of ["opened", "stored", "hushed", old]) {
      expectJson(await retried(() => atOwner.post(`${base}/databases/${name}/collections`, { name: "notes", mode: "Schemaless" }, { token })), 201, `create ${name}.notes`);
      await add(atOwner, name, "first");
      await until(`${name} reaches every server`, async () => (await has(atOther, name, "first")) && (await has(atThird, name, "first")));
    }
    const lock = new DatabaseSync(system(owner));
    lock.exec("pragma busy_timeout = 5000");
    const writes = quick.map((name) => atOwner.post(`${base}/databases/${name}/collections`, { name: "notes", mode: "Schemaless" }, { token }));
    await Promise.race(writes);
    lock.exec("begin immediate");
    await Promise.race([Promise.all(writes), delay(1_000)]);
    const stopping = endCalmly(owner);
    await delay(500);
    lock.exec("rollback");
    lock.close();
    equal((await Promise.all(writes)).map((answer) => answer.status), quick.map(() => 201), "the first writes before the stop");
    await stopping;
    equal(quick.map((name) => useOf(owner, name)), quick.map(() => "used"), "marks after a stop while they wait to be written");
    await endCalmly(other, third);
    markUse("unused", "opened", "stored", "hushed");
    markUse(null, old);
    nodes.forEach((node) => ["hushed", old].forEach((name) => loseFile(node, name)));
    const ledger = fs.readdirSync(owner.spec.dataDir, { recursive: true, encoding: "utf8" }).find((file) => file.endsWith("change-index.db"));
    ok(ledger !== undefined, "the owner keeps an index");
    const index = new DatabaseSync(path.join(owner.spec.dataDir, ledger));
    equal(index.prepare("delete from index_rows where db_key like ?").run(`%${old}`).changes, 1, "the owner no longer knows that it held the database");
    index.close();
    ownerSchedule.TS_BACKUPS_SCHEDULE_ENABLED = "false";
    nodes.forEach((node) => node.start());
    await Promise.all(nodes.map((node) => node.waitReady(startLimitMs)));
    equal(useOf(owner, "opened"), "unused", "the mark before the database is opened");
    ok(await has(atOwner, "opened", "first"), "the database is read");
    await until("the mark is set again when the database is opened", () => useOf(owner, "opened") === "used");
  });

  await step("the backup run names a loss that only the index of this server or of another one knows of, also when the mark says that the database was never used", async () => {
    await endCalmly(owner);
    await runBackups();
    await expectReports({ hushed: "0 saved, error", [old]: "0 saved, error", stored: "1 saved, quiet" });
    ok(linesAbout(old).some((line) => /server (gru-1|sjc-1) held it before/.test(line)), "another server tells that it held the database");
    await until("the mark is set again when the database is saved", () => useOf(owner, "stored") === "used");
    await until("a known loss is marked as used", () => useOf(owner, "hushed") === "used" && useOf(owner, old) === "used");
  });
}
