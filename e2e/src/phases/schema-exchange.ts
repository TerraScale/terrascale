import { randomBytes } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { arr, equal, obj, ok, str } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus, HttpClient } from "../http.ts";
import { linkedCollections, relationsIn } from "../linked-schema.ts";
import type { Step } from "../runner.ts";
import { reservePorts, resolveDotnetRoot, resolveServerBinary, startLimitMs } from "../server.ts";

const crowd = 250;
const processorLimitSeconds = 20;

const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

const processorSeconds = (pid: number | undefined): number => {
  const fields = fs.readFileSync(`/proc/${String(pid)}/stat`, "utf8").split(") ")[1]?.split(" ") ?? [];
  return (Number(fields[11]) + Number(fields[12])) / 100;
};

export async function schemaExchangePhase(_ctx: Context, step: Step): Promise<void> {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-schema-exchange-"));
  const nodes: ClusterNode[] = [];
  try {
    await run(root, nodes, step);
  } finally {
    await Promise.all(nodes.map((node) => node.stop()));
    fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
}

async function run(root: string, nodes: ClusterNode[], step: Step): Promise<void> {
  const [p1, i1, p2, i2] = (await reservePorts(4)).ports;
  ok(p1 !== undefined && i1 !== undefined && p2 !== undefined && i2 !== undefined, "four reserved ports");
  const peersFile = path.join(root, "peers.json");
  fs.writeFileSync(peersFile, JSON.stringify([i1, i2].map((port, i) => ({ nodeId: `gru-${i + 1}`, region: "gru", host: "127.0.0.1", internalHttpPort: port }))));
  const env = {
    TS_MASTER_KEY: randomBytes(24).toString("hex"),
    TS_PEER_SECRET: randomBytes(24).toString("hex"),
    TS_INTERNAL_BIND: "127.0.0.1",
    TS_PEERS_FILE: peersFile,
    TS_OIDC_ISSUER: "http://schema-exchange.test",
    TS_AUTH_RATE_LIMIT_PER_MINUTE: "6000",
    TS_TENANCY_AUTHORITY_NODE: "gru-1",
    TS_REPLICATION_INTERVAL_MS: "250",
  };
  const make = (name: string, port: number, internalPort: number): ClusterNode => {
    const dataDir = path.join(root, `${name}-data`);
    fs.mkdirSync(dataDir, { recursive: true });
    const node = new ClusterNode(resolveServerBinary(), resolveDotnetRoot(), { name, region: "gru", port, internalPort, dataDir, env: { ...env, TS_INTERNAL_PORT: String(internalPort) } });
    nodes.push(node);
    return node;
  };
  const [n1, n2] = [make("gru-1", p1, i1), make("gru-2", p2, i2)];
  const [h1, h2] = [new HttpClient(n1.url), new HttpClient(n2.url)];
  const boot = async (...started: readonly ClusterNode[]): Promise<void> => {
    for (const node of started) node.start();
    await Promise.all(started.map((node) => node.waitReady(startLimitMs)));
  };
  let token = "";
  let project = "";
  const send = (http: HttpClient, method: string, url: string, json?: object) => http.send(method, url, { token, ...(json === undefined ? {} : { json }), timeoutMs: 60_000 });
  const collections = async (http: HttpClient, url: string): Promise<readonly unknown[]> => {
    const listed = await send(http, "GET", `${url}/collections`);
    return listed.status === 200 ? arr(expectJson(listed, 200, "collections")["items"], "collections.items") : [];
  };
  const reaches = async (label: string, wanted: string, read: () => Promise<string>, limitMs = 30_000): Promise<void> => {
    const deadline = Date.now() + limitMs;
    let state = await read();
    while (state !== wanted && Date.now() < deadline) {
      await delay(100);
      state = await read();
    }
    equal(state, wanted, label);
  };
  const count = (items: readonly unknown[]): string => `${items.length} collections, ${relationsIn(items)} relations`;
  const database = async (name: string): Promise<string> => {
    expectJson(await send(h1, "POST", `${project}/databases`, { name }), 201, `database ${name}`);
    const url = `${project}/databases/${name}`;
    expectJson(await send(h1, "POST", `${url}/collections`, { name: "target", mode: "Schema", fields: [{ name: "title", type: "Text" }] }), 201, "target");
    await reaches(`the target of ${name} is on gru-2`, "1", async () => String((await collections(h2, url)).length));
    return url;
  };

  await step("boot two nodes for schema changes that cross", async () => {
    await boot(n1, n2);
    const registered = await h1.post("/auth/register", { email: `cross-${randomBytes(4).toString("hex")}@example.com`, password: "correct-horse-battery-staple", name: "Cross" });
    token = str(expectJson(registered, 201, "register")["token"], "token");
    project = `/projects/${str(expectJson(await send(h1, "POST", "/projects", { name: "cross" }), 201, "project")["id"], "project id")}`;
  });

  await step("a server that already has the collections of a template without their relations gets every relation from the server that applies it", async () => {
    const wanted = linkedCollections(64);
    const url = await database("halfway");
    expectJson(await send(h1, "POST", `${project}/schema-templates`, { name: "suite", version: 1, collections: wanted }), 200, "publish");
    await reaches("the template is known on gru-2", "200", async () => String((await send(h2, "GET", `${project}/schema-templates/suite/1`)).status));
    await n1.stop();
    expectJson(await send(h2, "POST", `${url}/collections/bulk/create`, { collections: wanted.map((collection) => ({ ...collection, relations: [] })) }), 201, "the collections alone on gru-2");
    await n2.stop();
    n1.start();
    await reaches("gru-1 applies the template alone", "applied", async () => {
      const rollout = await send(h1, "POST", `${project}/schema-rollouts`, { template: "suite", version: 1, databases: ["halfway"], preview: false }).catch(() => undefined);
      return rollout?.status === 200 ? str(obj(arr(expectJson(rollout, 200, "rollout")["items"], "items")[0], "item")["state"], "state") : "not ready";
    }, startLimitMs);
    n2.start();
    await n2.waitReady(startLimitMs);
    for (const [name, http] of [["gru-1", h1], ["gru-2", h2]] as const) {
      await reaches(`the template on ${name}`, count([...wanted, {}]), async () => count(await collections(http, url)));
    }
    const answer = async (http: HttpClient): Promise<string> => {
      const preview = expectJson(await send(http, "POST", `${project}/schema-rollouts`, { template: "suite", version: 1, databases: ["halfway"], preview: true }), 200, "preview");
      const item = obj(arr(preview["items"], "items")[0], "item");
      return `${String(item["state"])} ${String(item["complete"])}`;
    };
    for (const [name, http] of [["gru-1", h1], ["gru-2", h2]] as const) {
      await reaches(`${name} says that it has the whole template`, "applied true", () => answer(http));
    }
    await n1.stop();
    expectStatus(await send(h2, "DELETE", `${url}/collections/part_001/relations/parent`), 200, "drop one relation on gru-2");
    equal(await answer(h2), "applied false", "a server without one relation says so, although the template is recorded as applied");
    n1.start();
    await n1.waitReady(startLimitMs);
  });

  await step("one creation that points to a dropped collection does not make the receiving server repeat the others", async () => {
    const url = await database("dropped");
    await n1.stop();
    expectStatus(await send(h2, "DELETE", `${url}/collections/target`), 200, "drop the target on gru-2");
    await n2.stop();
    n1.start();
    await reaches("gru-1 serves alone", "1", async () => String((await collections(h1, url).catch(() => [])).length), startLimitMs);
    const made = Array.from({ length: crowd }, (_, i) => ({
      name: `made_${String(i).padStart(3, "0")}`,
      mode: "Schema",
      fields: [{ name: "title", type: "Text" }, ...(i === crowd - 1 ? [{ name: "target_id", type: "Ref", refCollection: "target", onDelete: "SetNull" }] : [])],
    }));
    for (let i = 0; i < crowd; i += 100) {
      expectJson(await send(h1, "POST", `${url}/collections/bulk/create`, { collections: made.slice(i, i + 100) }), 201, `create from ${i}`);
    }
    const linked = fs.readFileSync(peersFile, "utf8");
    fs.writeFileSync(peersFile, "[]");
    const internal = new HttpClient(str(n1.internalUrl, "gru-1 internal"));
    const headers = { "x-terrascale-peer-secret": env.TS_PEER_SECRET };
    await reaches("gru-1 has no peer", "0", async () => String(arr(expectJson(await internal.get("/internal/replication/status", { headers }), 200, "status")["peers"], "peers").length));
    await boot(n2);
    equal(arr(expectJson(await send(h2, "GET", `${url}/collections`), 200, "isolated collections")["items"], "items").length, 0, "gru-2 has received no creations");
    const before = processorSeconds(n2.pid);
    fs.writeFileSync(peersFile, linked);
    await reaches("gru-2 has the others", "true", async () => {
      const names = new Set((await collections(h2, url)).map((item) => obj(item, "collection")["name"]));
      return String(made.slice(0, -1).every((item) => names.has(item.name)));
    }, 90_000);
    const spent = processorSeconds(n2.pid) - before;
    ok(spent < processorLimitSeconds, `gru-2 used ${spent.toFixed(1)} s of processor time to receive ${crowd} collections`);
  });
}
