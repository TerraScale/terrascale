import { randomBytes } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { arr, equal, obj, ok, str } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus, HttpClient, type HttpResponse } from "../http.ts";
import type { Step } from "../runner.ts";
import { reservePorts, resolveDotnetRoot, resolveServerBinary, startLimitMs } from "../server.ts";

const quietLimitMs = 30_000;
const parallelReads = 12;
const sentWithinMs = 2_000;

const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

const openFiles = (pid: number): string[] =>
  fs.readdirSync(`/proc/${pid}/fd`).flatMap((fd) => {
    try {
      return [fs.readlinkSync(`/proc/${pid}/fd/${fd}`)];
    } catch {
      return [];
    }
  });

const connections = (node: ClusterNode, project: string, database = "store"): number =>
  openFiles(node.pid ?? 0).filter((file) => file.endsWith(".db-wal") && path.basename(file).startsWith(`p_${project}_${database}.`)).length;

const logBytes = (node: ClusterNode, project: string): number =>
  openFiles(node.pid ?? 0).filter((file) => path.basename(file) === `p_${project}_store.db-wal`).reduce((total, file) => total + fs.statSync(file).size, 0);

export async function quietDatabasesPhase(_ctx: Context, step: Step): Promise<void> {
  if (process.platform !== "linux") return;
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-quiet-databases-"));
  const nodes: ClusterNode[] = [];
  try {
    const [p1, i1, p2, i2] = (await reservePorts(4)).ports;
    ok(p1 !== undefined && i1 !== undefined && p2 !== undefined && i2 !== undefined, "four reserved ports");
    const peersFile = path.join(root, "peers.json");
    fs.writeFileSync(peersFile, JSON.stringify([i1, i2].map((port, i) => ({ nodeId: `gru-${i + 1}`, region: "gru", host: "127.0.0.1", internalHttpPort: port }))));
    const shared = {
      TS_MASTER_KEY: randomBytes(24).toString("hex"),
      TS_PEER_SECRET: randomBytes(24).toString("hex"),
      TS_INTERNAL_BIND: "127.0.0.1",
      TS_PEERS_FILE: peersFile,
      TS_OIDC_ISSUER: "http://quiet-databases.test",
      TS_TENANCY_AUTHORITY_NODE: "gru-1",
      TS_REPLICATION_INTERVAL_MS: "250",
      TS_S3_LOCAL_DIR: path.join(root, "objects"),
      TS_TIERED_ENABLED: "true",
    };
    for (const [name, port, internalPort] of [["gru-1", p1, i1], ["gru-2", p2, i2]] as const) {
      const dataDir = path.join(root, name);
      fs.mkdirSync(dataDir);
      const node = new ClusterNode(resolveServerBinary(), resolveDotnetRoot(), { name, region: "gru", port, internalPort, dataDir, env: { ...shared, TS_INTERNAL_PORT: String(internalPort) } });
      nodes.push(node);
      node.start();
    }
    await Promise.all(nodes.map((node) => node.waitReady(startLimitMs)));
    await run(nodes, step);
  } finally {
    await Promise.all(nodes.map((node) => node.stop()));
    fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
}

async function run(nodes: readonly ClusterNode[], step: Step): Promise<void> {
  const [first, second] = nodes;
  ok(first !== undefined && second !== undefined, "two servers");
  const [h1, h2] = [new HttpClient(first.url), new HttpClient(second.url)];
  const session = expectJson(await h1.post("/auth/register", { email: `quiet-${randomBytes(4).toString("hex")}@example.com`, password: "correct-horse-battery-staple", name: "Quiet" }), 201, "register");
  const auth = { token: str(session["token"], "token") };
  const project = str(expectJson(await h1.post("/projects", { name: "quiet" }, auth), 201, "project")["id"], "project id");
  const base = `/projects/${project}/databases/store`;
  const documents = `${base}/collections/items/documents`;
  const until = async (label: string, holds: () => Promise<boolean> | boolean, seen: () => string = () => ""): Promise<void> => {
    const deadline = Date.now() + quietLimitMs;
    while (!(await holds())) {
      ok(Date.now() < deadline, `${label} within ${quietLimitMs} ms${seen()}`);
      await delay(250);
    }
  };
  const quiet = async (label: string): Promise<void> => {
    for (const node of nodes) {
      await until(`${label}: ${node.spec.name} keeps one connection`, () => connections(node, project) === 1, () => `, it has ${connections(node, project)}`);
      await until(`${label}: ${node.spec.name} has an empty log`, () => logBytes(node, project) === 0, () => `, it has ${logBytes(node, project)} bytes`);
    }
  };

  await step("a database that rests keeps one connection on every server", async () => {
    expectJson(await h1.post(`/projects/${project}/databases`, { name: "store" }, auth), 201, "database");
    expectJson(await h1.post(`${base}/collections`, { name: "items", mode: "Schema", fields: [{ name: "title", type: "Text", required: true }, { name: "count", type: "Whole" }] }, auth), 201, "collection");
    for (let i = 0; i < 20; i++) expectStatus(await h1.post(documents, { id: `d${i}`, title: `title ${i}`, count: i }, auth), 201, `document ${i}`);
    await until("the second server has the documents", async () => (await h2.get(`${documents}/d19`, auth)).status === 200);
    await Promise.all([h1, h2].flatMap((http) => Array.from({ length: parallelReads }, (_, i) => http.post(`${base}/collections/items/query`, { where: { op: "Gte", field: "count", value: i }, limit: 20 }, auth))));
    await quiet("after the first work");
    expectJson(await h1.post(`/projects/${project}/databases`, { name: "unread" }, auth), 201, "a database that nobody reads");
    expectJson(await h1.post(`/projects/${project}/databases/unread/collections`, { name: "items", mode: "Schemaless" }, auth), 201, "its collection");
    await until("a database that nobody reads keeps one connection", () => connections(first, project, "unread") === 1, () => `, it has ${connections(first, project, "unread")}`);
  });

  await step("the kept connection reads, writes, exports and passes changes on, and the database rests again", async () => {
    const read = expectJson(await h1.get(`${documents}/d3`, auth), 200, "read after the rest");
    equal(obj(read["data"], "data")["title"], "title 3", "the document is right");
    expectStatus(await h1.post(documents, { id: "after", title: "written after the rest", count: 100 }, auth), 201, "write after the rest");
    expectStatus(await h1.post(`${base}/transactions`, { operations: [{ op: "Create", collection: "items", id: "t1", data: { title: "one", count: 101 } }, { op: "Delete", collection: "items", id: "d0" }] }, auth), 200, "transaction after the rest");
    await until("the second server has the changes", async () => (await h2.get(`${documents}/t1`, auth)).status === 200 && (await h2.get(`${documents}/d0`, auth)).status === 404);
    await quiet("after the writes");
    expectStatus(await h2.post(documents, { id: "back", title: "from the second server", count: 102 }, auth), 201, "write on the second server");
    await until("the first server has it", async () => (await h1.get(`${documents}/back`, auth)).status === 200);
    await quiet("after a change from the other server");
    const exported = (await h1.get(`${base}/collections/items/export`, auth)).text.trim().split("\n").length;
    equal(exported, 22, "the export has every document");
    const answers = await Promise.all(Array.from({ length: parallelReads }, () => h1.post(`${base}/collections/items/query`, { sort: [{ field: "count", direction: "Desc" }], limit: 3 }, auth)));
    for (const answer of answers) {
      equal(arr(expectJson(answer, 200, "query")["items"], "items").map((item) => obj(item, "item")["id"]), ["back", "t1", "after"], "parallel queries after the rest agree");
    }
    await quiet("at the end");
  });

  await step("a new field on a resting database is seen by the kept connection", async () => {
    expectStatus(await h1.post(`${base}/collections/items/fields`, { field: { name: "color", type: "Text" } }, auth), 200, "add a field");
    await quiet("after the new field");
    expectStatus(await h1.post(documents, { id: "red", title: "with a color", count: 103, color: "red" }, auth), 201, "write the new field");
    const found = expectJson(await h1.post(`${base}/collections/items/query`, { where: { op: "Eq", field: "color", value: "red" } }, auth), 200, "query the new field");
    equal(arr(found["items"], "items").length, 1, "the new field is found");
  });

  await step("indexes created on a resting database hold up neither reads nor writes, and it rests again", async () => {
    await quiet("before the indexes");
    let creating = true;
    let written = 0;
    const readers = Array.from({ length: 4 }, async () => {
      while (creating) {
        equal(obj(expectJson(await h1.get(`${documents}/d3`, auth), 200, "read beside the indexes")["data"], "data")["title"], "title 3", "the document is right beside the indexes");
      }
    });
    const writer = (async () => {
      while (creating) {
        expectStatus(await h1.post(documents, { id: `beside${written}`, title: "beside the indexes", count: 200 + written }, auth), 201, "write beside the indexes");
        written++;
      }
    })();
    try {
      for (const [name, fields] of [["by_title", ["title"]], ["by_count", ["count"]], ["by_both", ["title", "count"]]] as const) {
        expectStatus(await h1.post(`${base}/collections/items/indexes`, { name, fields }, auth), 201, `index ${name}`);
      }
    } finally {
      creating = false;
    }
    await Promise.all([...readers, writer]);
    ok(written > 0, "writes went on beside the indexes");
    await quiet("after the indexes");
    for (const http of [h1, h2]) {
      const found = expectJson(await http.post(`${base}/collections/items/query`, { where: { op: "Eq", field: "title", value: "beside the indexes" }, limit: 1 }, auth), 200, "query on a new index after the rest");
      equal(arr(found["items"], "items").length, 1, "the new index finds a document after the rest");
    }
    await until("the second server has every document", async () => (await h2.get(`${documents}/beside${written - 1}`, auth)).status === 200);
  });

  await step("a resting database that just got a change from the other server is sent to object storage at once, and reads and writes are answered meanwhile", async () => {
    await quiet("before the change");
    expectStatus(await h2.post(documents, { id: "before", title: "before object storage", count: 104 }, auth), 201, "write on the second server");
    await until("the first server has the change", async () => (await h1.get(`${documents}/before`, auth)).status === 200);
    const began = Date.now();
    const timed = async (request: Promise<HttpResponse>): Promise<[number, number]> => [(await request).status, Date.now() - began];
    const evict = async (): Promise<HttpResponse> => {
      let answer = await h1.post(`${base}/evict`, {}, auth);
      while (answer.status === 409 && Date.now() - began < sentWithinMs) answer = await h1.post(`${base}/evict`, {}, auth);
      return answer;
    };
    const sent = timed(evict());
    await delay(20);
    const answers = await Promise.all([sent, timed(h1.get(`${documents}/before`, auth)), timed(h1.post(documents, { id: "meanwhile", title: "written meanwhile", count: 105 }, auth))]);
    equal(answers.map(([status]) => status), [200, 200, 201], "object storage, read and write");
    ok(answers.every(([, ms]) => ms < sentWithinMs), `all within ${sentWithinMs} ms: ${answers.map(([, ms]) => ms).join(", ")}`);
    expectStatus(await h1.get(`${documents}/meanwhile`, auth), 200, "the write is kept");
  });
}
