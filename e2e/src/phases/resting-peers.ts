import { randomBytes } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { equal, obj, ok, str } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { expectJson, HttpClient, type HttpResponse } from "../http.ts";
import type { Step } from "../runner.ts";
import { reservePorts, resolveDotnetRoot, resolveServerBinary, serverLimits, startLimitMs } from "../server.ts";
import { upgradeToPro } from "./files-billing.ts";

const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

export async function restingPeersPhase(_ctx: Context, step: Step): Promise<void> {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-resting-peers-"));
  const nodes: ClusterNode[] = [];
  try {
    await runRestingPeers(root, nodes, step);
  } finally {
    await Promise.all(nodes.map((node) => node.stop()));
    fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
}

async function runRestingPeers(root: string, nodes: ClusterNode[], step: Step): Promise<void> {
  const { ports } = await reservePorts(4);
  const places = ["gru-1", "sjc-1"].map((name, i) => ({ name, port: ports[i * 2] ?? 0, internalPort: ports[i * 2 + 1] ?? 0 }));
  const peersFile = path.join(root, "peers.json");
  fs.writeFileSync(peersFile, JSON.stringify(places.map(({ name, internalPort }) => ({ nodeId: name, region: name.slice(0, 3), host: "127.0.0.1", internalHttpPort: internalPort }))));
  const shared = {
    TS_MASTER_KEY: randomBytes(24).toString("hex"),
    TS_PEER_SECRET: randomBytes(24).toString("hex"),
    TS_PEERS_FILE: peersFile,
    TS_INTERNAL_BIND: "127.0.0.1",
    TS_REPLICATION_INTERVAL_MS: "250",
    TS_OIDC_ISSUER: "http://resting-peers.test",
    TS_AUTH_RATE_LIMIT_PER_MINUTE: "6000",
    TS_TENANCY_AUTHORITY_NODE: "gru-1",
    TS_STRIPE_WEBHOOK_SECRET: serverLimits.stripeWebhookSecret,
    TS_STRIPE_PRICE_PRO: serverLimits.stripeProPriceId,
    TS_S3_LOCAL_DIR: path.join(root, "objects"),
    TS_TIERED_ENABLED: "true",
  };
  const [first, second] = places.map((place) => {
    const dataDir = path.join(root, place.name);
    fs.mkdirSync(dataDir, { recursive: true });
    const node = new ClusterNode(resolveServerBinary(), resolveDotnetRoot(), { ...place, region: place.name.slice(0, 3), dataDir, env: { ...shared, TS_INTERNAL_PORT: String(place.internalPort) } });
    nodes.push(node);
    return node;
  });
  ok(first !== undefined && second !== undefined, "two servers");
  const atFirst = new HttpClient(first.url);
  const atSecond = new HttpClient(second.url);
  let token = "";
  let base = "";

  const until = async (label: string, probe: () => Promise<boolean>): Promise<void> => {
    const deadline = Date.now() + 60_000;
    while (!(await probe())) {
      ok(Date.now() < deadline, `${label}\n${nodes.map((node) => node.logs.dump().split("\n").slice(-40).join("\n")).join("\n")}`);
      await delay(100);
    }
  };
  const notes = (name: string): string => `${base}/databases/${name}/collections/notes`;
  const document = (client: HttpClient, name: string, id: string): Promise<HttpResponse> => client.get(`${notes(name)}/documents/${id}`, { token });
  const arrives = (client: HttpClient, name: string, id: string): Promise<void> =>
    until(`${id} of ${name} arrives`, async () => (await document(client, name, id)).status === 200);
  const write = async (client: HttpClient, name: string, id: string): Promise<void> => {
    expectJson(await client.post(`${notes(name)}/documents`, { id, text: id }, { token }), 201, `write ${id}`);
  };
  const tier = async (client: HttpClient, name: string): Promise<unknown> =>
    expectJson(await client.get(`${base}/databases/${name}/storage`, { token }), 200, `storage of ${name}`)["tier"];
  const rest = async (name: string, ...clients: HttpClient[]): Promise<void> => {
    for (const client of clients) {
      await until(`${name} rests`, async () => (await client.post(`${base}/databases/${name}/evict`, {}, { token })).status === 200);
    }
  };
  const wake = async (client: HttpClient, name: string): Promise<void> => {
    expectJson(await client.post(`${notes(name)}/query`, { limit: 1, where: { op: "Eq", field: "text", value: "first" } }, { token }), 200, `query ${name}`);
    equal(await tier(client, name), "hot", `the query wakes ${name}`);
  };

  await step("a database that a user wakes on one server keeps resting on the other, whoever wrote it", async () => {
    nodes.forEach((node) => node.start());
    await Promise.all(nodes.map((node) => node.waitReady(startLimitMs)));
    const registered = expectJson(await atFirst.post("/auth/register", { email: `peers-${randomBytes(4).toString("hex")}@example.com`, password: "correct-horse-battery-staple", name: "Peers" }), 201, "register");
    const session = str(registered["token"], "session");
    await upgradeToPro(atFirst, str(obj(registered["user"], "user")["id"], "user id"));
    base = `/projects/${str(expectJson(await atFirst.post("/projects", { name: "peers" }, { token: session }), 201, "create project")["id"], "project id")}`;
    token = str(expectJson(await atFirst.post(`${base}/keys`, { name: "peers", scopes: ["read", "write", "admin"] }, { token: session }), 201, "create key")["secret"], "api key");
    for (const name of ["own", "both", "restored"]) {
      expectJson(await atFirst.post(`${base}/databases`, { name }, { token }), 201, `create ${name}`);
      expectJson(await atFirst.post(`${base}/databases/${name}/collections`, { name: "notes", mode: "Schemaless" }, { token }), 201, `create ${name}.notes`);
      await write(atFirst, name, "first");
      await arrives(atSecond, name, "first");
    }
    await write(atSecond, "both", "second");
    await arrives(atFirst, "both", "second");
    for (const name of ["own", "both"]) {
      await rest(name, atSecond, atFirst);
      await wake(atFirst, name);
    }
    await delay(5_000);
  });

  await step("changes that only one server has still arrive when the other copy rested", async () => {
    await write(atFirst, "own", "later");
    await arrives(atSecond, "own", "later");
    await rest("both", atFirst);
    await first.stop();
    await write(atSecond, "both", "alone");
    await rest("both", atSecond);
    first.start();
    await first.waitReady(startLimitMs);
    await wake(atFirst, "both");
    await arrives(atFirst, "both", "alone");
  });

  await step("a restore on one server replaces the copy that rests on the other", async () => {
    const timed = async <T>(label: string, run: () => Promise<T>): Promise<T> => {
      const begun = Date.now();
      try { return await run(); } catch (error) { console.log(nodes.map((node) => node.logs.dump().split("\n").slice(-60).join("\n")).join("\n=====\n")); throw new Error(`HANGS: ${label} ${String(error)}`); } finally { console.log(`TIMED ${label} ${Date.now() - begun} ms`); }
    };
    const backup = str(expectJson(await timed("backup", () => atFirst.post(`${base}/databases/restored/backups`, {}, { token, timeoutMs: 60_000 })), 201, "back up")["id"], "backup id");
    await timed("write", () => write(atFirst, "restored", "undone"));
    await timed("arrive", () => arrives(atSecond, "restored", "undone"));
    const sendEvict = Date.now();
    let done = false;
    const evicting = atSecond.post(`${base}/databases/restored/evict`, {}, { token, timeoutMs: 100_000 }).then((r) => { done = true; console.log(`TIMED evict ${Date.now() - sendEvict} ms ${r.status} ${r.text.slice(0, 300)}`); }, (e) => { done = true; console.log(`TIMED evict ${Date.now() - sendEvict} ms ${String(e)}`); });
    await delay(1_000);
    for (let i = 0; i < 6 && !done; i++) {
      const at = Date.now();
      const r = await document(atSecond, "restored", "first").then((x) => String(x.status), String);
      const mid = Date.now();
      const w = await atSecond.post(`${notes("restored")}/documents`, { id: `probe${i}`, text: "x" }, { token }).then((x) => String(x.status), String);
      console.log(`TIMED probe ${i} at ${at - sendEvict} read ${r} ${mid - at} ms, write ${w} ${Date.now() - mid} ms`);
      await delay(2_000);
    }
    await evicting;
    await timed("rest second", () => rest("restored", atSecond));
    await timed("rest first", () => rest("restored", atFirst));
    expectJson(await timed("restore", () => atFirst.post(`${base}/databases/restored/backups/${backup}/restore`, {}, { token, timeoutMs: 60_000 })), 200, "restore");
    await timed("arrive restored", () => until("the restored content reaches the other server", async () => (await document(atSecond, "restored", "undone")).status === 404 && (await document(atSecond, "restored", "first")).status === 200));
  });
}
