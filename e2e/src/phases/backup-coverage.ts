import { randomBytes } from "node:crypto";
import fs from "node:fs";
import http from "node:http";
import type { AddressInfo } from "node:net";
import os from "node:os";
import path from "node:path";
import { arr, equal, obj, ok, str } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { expectJson, HttpClient } from "../http.ts";
import type { Step } from "../runner.ts";
import { reservePorts, resolveDotnetRoot, resolveServerBinary, serverLimits, startLimitMs } from "../server.ts";
import { upgradeToPro } from "./files-billing.ts";
import { directoryOf } from "./tenant-lifecycle.ts";

const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

class Gateway {
  readonly blocked = new Set<string>();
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
      const forwarded = http.request({ host: "127.0.0.1", port: target, method: request.method, path: url, headers: request.headers }, (answer) => {
        response.writeHead(answer.statusCode ?? 502, answer.headers);
        answer.pipe(response);
      });
      forwarded.on("error", () => response.destroy());
      request.pipe(forwarded);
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
  const [ownerPort, ownerInternal, otherPort, otherInternal] = (await reservePorts(4)).ports;
  ok(ownerPort !== undefined && ownerInternal !== undefined && otherPort !== undefined && otherInternal !== undefined, "four reserved ports");
  const [toOwner, toOther] = await Promise.all([Gateway.start(ownerInternal), Gateway.start(otherInternal)]);
  gateways.push(toOwner.gateway, toOther.gateway);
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
    TS_BACKUPS_SCHEDULE_ENABLED: "true",
    TS_BACKUPS_PACE_MS: "0",
  };
  const regionOf = (name: string): string => name.slice(0, 3);
  const create = (name: string, port: number, internalPort: number, peer: string, peerPort: number): ClusterNode => {
    const dataDir = path.join(root, name);
    fs.mkdirSync(dataDir, { recursive: true });
    const peersFile = path.join(root, `${name}-peers.json`);
    fs.writeFileSync(peersFile, JSON.stringify([
      { nodeId: name, region: regionOf(name), host: "127.0.0.1", internalHttpPort: internalPort },
      { nodeId: peer, region: regionOf(peer), host: "127.0.0.1", internalHttpPort: peerPort },
    ]));
    const node = new ClusterNode(resolveServerBinary(), resolveDotnetRoot(), { name, region: regionOf(name), port, internalPort, dataDir, env: { ...shared, TS_PEERS_FILE: peersFile, TS_INTERNAL_PORT: String(internalPort) } });
    nodes.push(node);
    return node;
  };
  const owner = create("fra-1", ownerPort, ownerInternal, "gru-1", toOther.port);
  const other = create("gru-1", otherPort, otherInternal, "fra-1", toOwner.port);
  const atOwner = new HttpClient(owner.url);
  const atOther = new HttpClient(other.url);
  let token = "";
  let base = "";
  let unused = "";

  const filesOf = (node: ClusterNode, name: string): string[] =>
    fs.readdirSync(path.join(node.spec.dataDir, "dbs"), { recursive: true, encoding: "utf8" })
      .filter((file) => /\.db(-wal|-shm)?$/.test(file) && path.basename(file).includes(`_${name}.db`))
      .map((file) => path.join(node.spec.dataDir, "dbs", file));
  const loseFile = (node: ClusterNode, name: string): void => {
    const files = filesOf(node, name);
    ok(files.length > 0, `${name} has a file on ${node.spec.name}`);
    files.forEach((file) => fs.rmSync(file));
  };
  const linesAbout = (name: string): string[] => owner.logs.dump().split("\n").filter((line) => line.includes(name) && /backup|Data missing/i.test(line));
  const add = async (client: HttpClient, name: string, id: string): Promise<void> => {
    expectJson(await client.post(`${base}/databases/${name}/collections/notes/documents`, { id, n: 1 }, { token }), 201, `write ${id} to ${name}`);
  };
  const fill = async (client: HttpClient, name: string): Promise<void> => {
    expectJson(await client.post(`${base}/databases`, { name }, { token }), 201, `create ${name}`);
    expectJson(await client.post(`${base}/databases/${name}/collections`, { name: "notes", mode: "Schemaless" }, { token }), 201, `create ${name}.notes`);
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
  const runBackups = async (): Promise<void> => {
    const runs = (): number => owner.logs.dump().split("Scheduled backups finished").length;
    const before = runs();
    owner.start();
    await owner.waitReady(startLimitMs);
    await until("the scheduled backups run", () => runs() > before, 60_000);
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
    const seen = Object.fromEntries(await Promise.all(Object.keys(expected).map(async (name) => [name, await report(name === "unused" ? unused : name)] as const)));
    if (JSON.stringify(seen) !== JSON.stringify(expected)) {
      console.log(owner.logs.dump().split("\n").filter((line) => /"LogLevel":"(Warning|Error)"|backup/i.test(line)).join("\n"));
    }
    equal(seen, expected, "what the backup run did with each database");
  };

  await step("two servers hold databases in every state a backup can meet", async () => {
    nodes.forEach((node) => node.start());
    await Promise.all(nodes.map((node) => node.waitReady(startLimitMs)));
    const registered = expectJson(await atOwner.post("/auth/register", { email: `backup-${randomBytes(4).toString("hex")}@example.com`, password: "correct-horse-battery-staple", name: "Backup" }), 201, "register");
    const session = str(registered["token"], "session");
    await upgradeToPro(atOwner, str(obj(registered["user"], "user")["id"], "user id"));
    const project = str(expectJson(await atOwner.post("/projects", { name: "backup" }, { token: session }), 201, "create project")["id"], "project id");
    base = `/projects/${project}`;
    token = str(expectJson(await atOwner.post(`${base}/keys`, { name: "backup", scopes: ["read", "write", "admin"] }, { token: session }), 201, "create key")["secret"], "api key");
    await until("the key reaches the other server", async () => (await atOther.get(`${base}/databases`, { token })).status === 200);
    const template = { name: "tasks", version: 1, collections: [{ name: "notes", mode: "Schema", fields: [{ name: "n", type: "Text" }] }] };
    expectJson(await atOwner.post(`${base}/schema-templates`, template, { token }), 200, "publish template");
    const types = [{ key: "club", label: "Club", databases: [{ name: "main", template: "tasks", version: 1 }] }];
    expectJson(await atOwner.send("PUT", `${base}/tenancy`, { token, json: { personalDatabases: false, types } }), 200, "configure tenants");
    const tenant = str(expectJson(await atOwner.post(`${base}/tenants`, { type: "club", externalId: "club", displayName: "Club" }, { token }), 200, "create tenant")["id"], "tenant id");
    unused = str((await directoryOf(atOwner, project, tenant, token))[0]?.["name"], "tenant database");
    for (const name of ["healthy", "elsewhere", "behind", "lost", "onlydown"]) await fill(atOwner, name);
    for (const name of ["healthy", "elsewhere", "behind", "lost", "onlydown"]) await until(`${name} reaches the other server`, () => has(atOther, name, "first"));
    equal(filesOf(owner, unused).length + filesOf(other, unused).length, 0, "the unused database has no file");
  });

  await step("each database is saved, named as missing, or passed over in silence when it was never used", async () => {
    await Promise.all([owner.stop(), other.stop()]);
    loseFile(owner, "elsewhere");
    loseFile(owner, "lost");
    loseFile(other, "lost");
    other.start();
    await other.waitReady(startLimitMs);
    expectJson(await atOther.post(`${base}/databases`, { name: "newcomer" }, { token }), 201, "create newcomer");
    await add(atOther, "behind", "second");
    toOther.gateway.blocked.add("behind");
    toOwner.gateway.blocked.add("behind");
    await runBackups();
    await expectReports({ unused: "0 saved, quiet", healthy: "1 saved, quiet", elsewhere: "1 saved, quiet", newcomer: "1 saved, quiet", behind: "0 saved, warning", lost: "0 saved, error" });
    ok(await has(atOwner, "elsewhere", "first"), "the copy fetched for the backup holds the data");
  });

  await step("a database that caught up is saved, and one whose only server is down is never taken for an empty one", async () => {
    toOther.gateway.blocked.clear();
    toOwner.gateway.blocked.clear();
    await until("the owner catches up", () => has(atOwner, "behind", "second"));
    await Promise.all([owner.stop(), other.stop()]);
    loseFile(owner, "onlydown");
    const before = linesAbout(unused).length;
    await runBackups();
    await expectReports({ behind: "1 saved, warning", onlydown: "1 saved, warning" });
    equal(linesAbout(unused).length, before + 1, "an unused database is reported while a server cannot be asked");
  });
}
