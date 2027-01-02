import { randomBytes } from "node:crypto";
import fs from "node:fs";
import net from "node:net";
import os from "node:os";
import path from "node:path";
import { DatabaseSync } from "node:sqlite";
import { arr, equal, field, obj, ok, str } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus, HttpClient } from "../http.ts";
import type { Step } from "../runner.ts";
import { reservePorts, resolveDotnetRoot, resolveServerBinary, serverLimits } from "../server.ts";
import { buildWasmFixture, deployWasmRelease, parseJsonReply, sendToApp } from "../wasm-fixtures.ts";
import { upgradeToPro } from "./files-billing.ts";
import { waitForRoute } from "./wasm-apps.ts";

const waitedForDisk = (): number => {
  const pressure = "/proc/pressure/io";
  return fs.existsSync(pressure) ? Number(/^some .*total=(\d+)/.exec(fs.readFileSync(pressure, "utf8"))?.[1] ?? "0") / 1_000 : 0;
};

const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

export async function cleanStopPhase(_ctx: Context, step: Step): Promise<void> {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-clean-stop-"));
  const nodes: ClusterNode[] = [];
  try {
    await runStops(root, nodes, step);
  } finally {
    await Promise.all(nodes.map((node) => node.stop()));
    fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
}

async function runStops(root: string, nodes: ClusterNode[], step: Step): Promise<void> {
  const [p1, i1, p2, i2] = (await reservePorts(4)).ports;
  ok(p1 !== undefined && i1 !== undefined && p2 !== undefined && i2 !== undefined, "four reserved ports");
  const peersFile = path.join(root, "peers.json");
  fs.writeFileSync(peersFile, JSON.stringify([
    { nodeId: "gru-1", region: "gru", host: "127.0.0.1", internalHttpPort: i1 },
    { nodeId: "gru-2", region: "gru", host: "127.0.0.1", internalHttpPort: i2 },
  ]));
  const env = {
    TS_MASTER_KEY: randomBytes(24).toString("hex"),
    TS_PEER_SECRET: randomBytes(24).toString("hex"),
    TS_INTERNAL_BIND: "127.0.0.1",
    TS_PEERS_FILE: peersFile,
    TS_APPS_DOMAIN: "localhost",
    TS_OIDC_ISSUER: "http://clean-stop.test",
    TS_AUTH_RATE_LIMIT_PER_MINUTE: "6000",
    TS_TENANCY_AUTHORITY_NODE: "gru-1",
    TS_REPLICATION_INTERVAL_MS: "250",
    TS_STRIPE_WEBHOOK_SECRET: serverLimits.stripeWebhookSecret,
    TS_STRIPE_PRICE_PRO: serverLimits.stripeProPriceId,
    TS_STRIPE_PRICE_ENTERPRISE: serverLimits.stripeEnterprisePriceId,
  };
  const makeNode = (name: string, port: number, internalPort: number): ClusterNode => {
    const dataDir = path.join(root, name);
    fs.mkdirSync(dataDir);
    const node = new ClusterNode(resolveServerBinary(), resolveDotnetRoot(), { name, region: "gru", port, internalPort, dataDir, env: { ...env, TS_INTERNAL_PORT: String(internalPort) } });
    nodes.push(node);
    return node;
  };
  const n1 = makeNode("gru-1", p1, i1);
  const n2 = makeNode("gru-2", p2, i2);
  const h1 = new HttpClient(n1.url);
  const h2 = new HttpClient(n2.url);
  const stop = async (node: ClusterNode): Promise<number> => {
    const started = performance.now();
    process.kill(node.pid ?? 0, "SIGTERM");
    equal((await node.waitExit(30_000))?.code, 0, `${node.spec.name} stops by itself within 30 s`);
    return performance.now() - started;
  };
  const stoppedCleanly = (node: ClusterNode): boolean =>
    fs.readdirSync(node.spec.dataDir, { recursive: true, encoding: "utf8" }).some((file) => file.endsWith("change-index.fence"));

  let token = "";
  let base = "";
  let project = "";
  let app: { readonly version: string; readonly url: URL } | undefined;
  await step("two servers with an app whose instances live long and save their state when they stop", async () => {
    nodes.forEach((node) => node.start());
    await Promise.all(nodes.map((node) => node.waitReady(90_000)));
    const email = `stop-${randomBytes(4).toString("hex")}@example.com`;
    token = str(expectJson(await h1.post("/auth/register", { email, password: "clean-stop-password-1234", name: "Clean Stop" }), 201, "sign up")["token"], "token");
    const projectId = str(expectJson(await h1.post("/projects", { name: "clean_stop" }, { token }), 201, "project")["id"], "project id");
    project = `/projects/${projectId}`;
    base = `${project}/databases/state`;
    expectStatus(await h1.post(`/projects/${projectId}/databases`, { name: "state" }, { token }), 201, "database");
    expectStatus(await h1.post(`${base}/collections`, { name: "stops", mode: "Schemaless" }, { token }), 201, "collection");
    const { bytes } = await buildWasmFixture("ts");
    app = await deployWasmRelease(h1, token, projectId, "counter", bytes, {
      abi: 2, name: "counter", wire: "json", instances: "long-lived", databases: { main: { name: "state", access: "write" } },
    });
    for (const node of nodes) await waitForRoute(node.url, app.url, "/health", app.version);
  });

  await step("a stop lets an app instance save its state first: the other server has it when the stop ends, and the next start is clean", async () => {
    const counter = app ?? { version: "", url: new URL(n1.url) };
    const visit = async (): Promise<Record<string, unknown>> => parseJsonReply(await sendToApp(n1.url, counter.url, "GET", "/counter"), 200, "visit");
    await visit();
    const last = await visit();
    const id = str(field(last, "instance.id", "visit"), "instance id");
    await delay(1_500);
    await stop(n1);
    const saved = expectJson(await h2.get(`${base}/collections/stops/documents/${id}`, { token }), 200, "the state is on the other server when the stop ends");
    const data = obj(saved["data"] ?? saved, "saved state");
    equal([data["reason"], data["visits"]], ["shutdown", last["visits"]], "saved state");
    ok(stoppedCleanly(n1), "nothing was written after replication closed");
    n1.start();
    await n1.waitReady(60_000);
  });

  await step("a start whose version changes the system database first still trusts the check of the last clean stop", async () => {
    const file = path.join(n1.spec.dataDir, "dbs", "_system.db");
    const record = `${file}.clean`;
    const checkedAt = (): string => str(fs.readFileSync(record, "utf8").split("|")[1], "time of the last check");
    await stop(n1);
    const before = checkedAt();
    const db = new DatabaseSync(file);
    db.exec("DROP TABLE _ts_local_consumers; PRAGMA wal_checkpoint(TRUNCATE);");
    db.close();
    const { size, mtimeNs } = fs.statSync(file, { bigint: true });
    fs.writeFileSync(record, `${size}-${mtimeNs / 100n + 621_355_968_000_000_000n}|${before}`);
    n1.start();
    await n1.waitReady(60_000);
    await stop(n1);
    equal(checkedAt(), before, "the whole system database was not read again");
    n1.start();
    await n1.waitReady(60_000);
  });

  await step("a stop in the middle of a schema job is clean, and the job goes on after the start", async () => {
    await upgradeToPro(h1, str(expectJson(await h1.get("/auth/me", { token }), 200, "me")["id"], "user id"), serverLimits.stripeEnterprisePriceId);
    for (const version of [1, 2]) {
      const collections = Array.from({ length: 40 }, (_, i) => ({ name: `c${i}`, mode: "Schema", fields: [{ name: "title", type: "Text", required: true }, ...(version === 1 ? [] : [{ name: "added", type: "Text" }])] }));
      expectStatus(await h1.post(`${project}/schema-templates`, { name: "ledger", version, collections }, { token }), 200, `template version ${version}`);
    }
    const types = [{ key: "organization", label: "Organization", databases: [{ name: "ledger", template: "ledger", version: 1 }] }];
    expectStatus(await h1.send("PUT", `${project}/tenancy`, { token, json: { personalDatabases: false, types } }), 200, "tenancy");
    const databases: string[] = [];
    for (let i = 0; i < 72; i += 6) {
      databases.push(...await Promise.all(Array.from({ length: 6 }, async (_, j) => {
        const tenant = expectJson(await h1.post(`${project}/tenants`, { type: "organization", externalId: `t${i + j}`, displayName: "Tenant" }, { token }), 200, "tenant");
        const listed = expectJson(await h1.get(`${project}/database-directory?tenantId=${str(tenant["id"], "tenant id")}`, { token }), 200, "directory");
        const name = str(field(arr(listed["items"], "databases")[0], "database.name", "directory"), "database name");
        expectStatus(await h1.post(`${project}/databases/${name}/collections/c0/documents`, { title: "x" }, { token }), 201, "document");
        return name;
      })));
    }
    const isUpgraded = async (name: string): Promise<boolean> =>
      (await h1.get(`${project}/databases/${name}/collections/c39`, { token })).text.includes('"added"');
    const changed = async (): Promise<number> =>
      (await Promise.all(databases.map(isUpgraded))).filter(Boolean).length;
    const anyChanged = async (): Promise<boolean> => {
      for (let i = 0; i < databases.length; i += 6) {
        if ((await Promise.all(databases.slice(i, i + 6).map(isUpgraded))).some(Boolean)) return true;
      }
      return false;
    };
    await delay(1_000);
    const job = str(expectJson(await h1.post(`${project}/schema-rollout-jobs`, { template: "ledger", version: 2, fromVersion: 1, preview: false }, { token }), 200, "job")["id"], "job id");
    const started = Date.now() + 20_000;
    while (!await anyChanged() && Date.now() < started) await delay(10);
    await stop(n1);
    ok(stoppedCleanly(n1), "the schema job wrote nothing after replication closed");
    n1.start();
    await n1.waitReady(60_000);
    const during = await changed();
    ok(during > 0 && during < databases.length, `the stop came in the middle of the job: ${during} of ${databases.length}`);
    const until = Date.now() + 60_000;
    for (;;) {
      const state = arr(expectJson(await h1.get(`${project}/schema-rollout-jobs`, { token }), 200, "jobs")["items"], "jobs").map((item) => obj(item, "job")).find((item) => item["id"] === job)?.["state"];
      if (state === "completed" || Date.now() > until) break;
      await delay(250);
    }
    equal(await changed(), databases.length, "every database has the new schema");
  });

  await step("an export that nobody reads is cut, and does not take the time of the stop", async () => {
    expectStatus(await h1.post(`${base}/collections`, { name: "large", mode: "Schemaless" }, { token }), 201, "collection");
    const text = "x".repeat(200_000);
    for (let i = 0; i < 40; i += 8) {
      await Promise.all(Array.from({ length: 8 }, async (_, j) => expectStatus(await h1.post(`${base}/collections/large/documents`, { n: i + j, text }, { token }), 201, "document")));
    }
    const broken: string[] = [];
    let cut = { at: 0, disk: 0 };
    const sockets = await Promise.all([0, 1].map(() => new Promise<net.Socket>((resolve, reject) => {
      const socket = net.connect(p1, "127.0.0.1", () => socket.write(`GET ${base}/collections/large/export HTTP/1.1\r\nhost: 127.0.0.1:${p1}\r\nauthorization: Bearer ${token}\r\n\r\n`));
      socket.once("data", (head: Buffer) => {
        socket.pause();
        if (head.toString("latin1").startsWith("HTTP/1.1 200")) resolve(socket);
        else reject(new Error(head.toString("latin1").slice(0, 200)));
      });
      socket.on("error", (error: NodeJS.ErrnoException) => {
        broken.push(error.code ?? error.message);
        cut = { at: performance.now(), disk: waitedForDisk() };
      });
    })));
    try {
      const started = performance.now();
      const took = await stop(n1);
      const disk = waitedForDisk() - cut.disk;
      ok(stoppedCleanly(n1), "the stop was clean");
      equal(broken, ["ECONNRESET", "ECONNRESET"], "the callers see a broken download, not a complete one");
      ok(cut.at - started < 9_500, `the callers were cut after ${Math.round(cut.at - started)} ms`);
      ok(took - disk < 11_000, `the stop took ${Math.round(took)} ms, ${Math.round(disk)} ms of them with work waiting for the disk after the callers were cut`);
    } finally {
      for (const socket of sockets) socket.destroy();
    }
  });
}
