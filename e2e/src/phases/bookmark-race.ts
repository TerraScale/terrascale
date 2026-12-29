import { randomBytes } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { DatabaseSync } from "node:sqlite";
import { equal, ok, str } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { expectJson, HttpClient } from "../http.ts";
import type { Step } from "../runner.ts";
import { reservePorts, resolveDotnetRoot, resolveServerBinary } from "../server.ts";

const bookmarkHeader = "x-terrascale-bookmark";
const statusHeader = "x-terrascale-bookmark-status";
const writers = 8;
const rounds = 15;
const ownBatches = 4;
const signUps = 48;
const signUpsAtOnce = 2;
const readsPerSignUp = 6;
const waitsPerMinute = 30;
const refusalLimitMs = 1_500;

type Marked = { readonly label: string; readonly id: string; readonly bookmark: string };

function positions(dataDir: string, database: string): Map<string, number[]> {
  const files = fs.readdirSync(dataDir, { recursive: true, encoding: "utf8" }).filter((file) => file.endsWith(`_${database}.db`));
  equal(files.length, 1, `files of ${database} under ${dataDir}`);
  const db = new DatabaseSync(path.join(dataDir, files[0] ?? ""), { readOnly: true });
  try {
    const found = new Map<string, number[]>();
    for (const row of db.prepare("SELECT doc_id AS id, seq FROM _ts_oplog WHERE doc_id IS NOT NULL ORDER BY seq").all()) {
      const id = str(row["id"], "op document id");
      found.set(id, [...(found.get(id) ?? []), Number(row["seq"])]);
    }
    return found;
  } finally {
    db.close();
  }
}

function misplaced(node: string, marked: readonly Marked[], seqs: ReadonlyMap<string, readonly number[]>): string[] {
  const ends = [...new Set(marked.map(({ bookmark }) => Number(bookmark.split(":")[1])))].sort((a, b) => a - b);
  return marked.flatMap(({ label, id, bookmark }) => {
    const [origin, seq] = bookmark.split(":");
    const end = Number(seq);
    const start = ends[ends.indexOf(end) - 1] ?? 0;
    const own = seqs.get(id) ?? [];
    return origin === node && own.some((at) => at > start && at <= end) ? [] : [`${label}: at ${own.join(",")}, given ${bookmark} after ${start}`];
  });
}

export async function bookmarkRacePhase(_ctx: Context, step: Step): Promise<void> {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-bookmark-race-"));
  const nodes: ClusterNode[] = [];
  try {
    await runBookmarkRace(root, nodes, step);
  } finally {
    await Promise.all(nodes.map((node) => node.stop()));
    fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
}

async function runBookmarkRace(root: string, nodes: ClusterNode[], step: Step): Promise<void> {
  const binary = resolveServerBinary();
  const dotnetRoot = resolveDotnetRoot();
  const [p1, i1, p2, i2] = (await reservePorts(4)).ports;
  ok(p1 !== undefined && i1 !== undefined && p2 !== undefined && i2 !== undefined, "four reserved ports");
  const peersFile = path.join(root, "peers.json");
  fs.writeFileSync(peersFile, JSON.stringify([
    { nodeId: "gru-1", region: "gru", host: "127.0.0.1", internalHttpPort: i1 },
    { nodeId: "gru-2", region: "gru", host: "127.0.0.1", internalHttpPort: i2 },
  ]));
  const sharedEnv = {
    TS_MASTER_KEY: randomBytes(24).toString("hex"),
    TS_PEER_SECRET: randomBytes(24).toString("hex"),
    TS_INTERNAL_BIND: "127.0.0.1",
    TS_PEERS_FILE: peersFile,
    TS_OIDC_ISSUER: "http://bookmark-race.test",
    TS_AUTH_RATE_LIMIT_PER_MINUTE: "6000",
    TS_TENANCY_AUTHORITY_NODE: "gru-1",
  };
  const makeNode = (name: string, port: number, internalPort: number): ClusterNode => {
    const dataDir = path.join(root, `${name}-data`);
    fs.mkdirSync(dataDir, { recursive: true });
    const node = new ClusterNode(binary, dotnetRoot, { name, region: "gru", port, internalPort, dataDir, env: { ...sharedEnv, TS_INTERNAL_PORT: String(internalPort) } });
    nodes.push(node);
    return node;
  };
  const n1 = makeNode("gru-1", p1, i1);
  const n2 = makeNode("gru-2", p2, i2);
  const both = [new HttpClient(n1.url), new HttpClient(n2.url)] as const;
  const [h1, h2] = both;

  await step("boot two nodes of one region", async () => {
    n1.start();
    n2.start();
    await Promise.all([n1.waitReady(90_000), n2.waitReady(90_000)]);
  });

  await step("a new session is accepted at once on the other node with its bookmark, also for many people behind one address", async () => {
    const refused: string[] = [];
    for (let batch = 0; batch < signUps / signUpsAtOnce; batch++) {
      await Promise.all(Array.from({ length: signUpsAtOnce }, async (_, slot) => {
        const [writer, reader] = (batch + slot) % 2 === 0 ? [h1, h2] : [h2, h1];
        const made = await writer.post("/auth/register", { email: `new-${randomBytes(6).toString("hex")}@example.com`, password: "correct-horse-battery-staple", name: "New" });
        const session = str(expectJson(made, 201, "sign up")["token"], "token");
        const headers = { [bookmarkHeader]: str(made.headers.get(bookmarkHeader), "sign-up bookmark") };
        const reads = await Promise.all(Array.from({ length: readsPerSignUp }, async () => await reader.get("/projects", { token: session, headers })));
        refused.push(...reads.filter((read) => read.status !== 200).map((read) => `${batch}/${slot}: ${read.status} ${read.headers.get(statusHeader) ?? "none"}`));
      }));
    }
    ok(refused.length === 0, `no new session is refused (${refused.length} of ${signUps * readsPerSignUp}: ${refused.slice(0, 5).join("; ")})`);
  });

  await step("an ended or made-up session gets 401 quickly, and made-up ones may wait only a limited number of times", async () => {
    const made = await h1.post("/auth/register", { email: `gone-${randomBytes(6).toString("hex")}@example.com`, password: "correct-horse-battery-staple", name: "Gone" });
    const session = str(expectJson(made, 201, "sign up")["token"], "token");
    const bookmark = str(made.headers.get(bookmarkHeader), "sign-up bookmark");
    equal((await h2.get("/projects", { token: session, headers: { [bookmarkHeader]: bookmark } })).status, 200, "the session works before it ends");
    const ended = await h1.post("/auth/logout", {}, { token: session });
    ok(ended.status >= 200 && ended.status < 300, `sign out (${ended.status})`);
    const deadline = Date.now() + 10_000;
    while ((await h2.get("/projects", { token: session })).status !== 401) {
      ok(Date.now() < deadline, "the end of the session reaches the other node");
      await new Promise((resolve) => setTimeout(resolve, 50));
    }
    const endMark = str(ended.headers.get(bookmarkHeader), "sign-out bookmark");
    const [origin, seq, hlc] = bookmark.split(":");
    const ahead = `${origin}:${Number(seq) + 1_000_000}:${BigInt(hlc ?? "0") + (5_000n << 16n)}`;
    const refuse = async (label: string, token: string, mark: string | undefined): Promise<string> => {
      const started = performance.now();
      const read = await h2.get("/projects", { token, headers: mark === undefined ? {} : { [bookmarkHeader]: mark } });
      equal(read.status, 401, label);
      const took = performance.now() - started;
      ok(took < refusalLimitMs, `${label} is refused within ${refusalLimitMs} ms (took ${took.toFixed(0)})`);
      return read.headers.get(statusHeader) ?? "none";
    };
    const madeUp = (): string => `ts_sess_${randomBytes(32).toString("hex")}`;
    await refuse("an ended session with the bookmark of its end", session, endMark);
    await refuse("an ended session with its first bookmark", session, bookmark);
    await refuse("a made-up session without a bookmark", madeUp(), undefined);
    await refuse("a made-up session with a real bookmark", madeUp(), bookmark);
    await refuse("a made-up session with a made-up bookmark", madeUp(), ahead);
    const statuses: string[] = [];
    for (let attempt = 0; attempt < waitsPerMinute * 2 + 1; attempt++) {
      statuses.push(await refuse(`made-up session ${attempt}`, madeUp(), bookmark));
    }
    ok(statuses.includes("throttled"), "made-up sessions run out of waits");
  });

  let token = "";
  let project = "";
  const docs = (database: string): string => `/projects/${project}/databases/${database}/collections/c/documents`;
  const waitForCollection = async (database: string): Promise<void> => {
    for (const http of both) {
      const deadline = Date.now() + 15_000;
      while ((await http.get(`/projects/${project}/databases/${database}/collections/c`, { token })).status !== 200) {
        ok(Date.now() < deadline, `collection reaches ${http.baseUrl}`);
        await new Promise((resolve) => setTimeout(resolve, 100));
      }
    }
  };
  await step("parallel writes on both nodes, each read at once on the other with its bookmark, never answer reached without the write", async () => {
    const email = `race-${randomBytes(4).toString("hex")}@example.com`;
    token = str(expectJson(await h1.post("/auth/register", { email, password: "correct-horse-battery-staple", name: "Race" }), 201, "register")["token"], "token");
    project = str(expectJson(await h1.post("/projects", { name: "race" }, { token }), 201, "create project")["id"], "project id");
    expectJson(await h1.post(`/projects/${project}/databases`, { name: "race" }, { token }), 201, "create database");
    expectJson(await h1.post(`/projects/${project}/databases/race/collections`, { name: "c", mode: "Schemaless" }, { token }), 201, "create collection");
    await waitForCollection("race");
    const wrong: string[] = [];
    let reached = 0;
    await Promise.all(Array.from({ length: writers }, async (_, writer) => {
      for (let round = 0; round < rounds; round++) {
        const target = both[(writer + round) % 2] ?? h1;
        const reader = target === h1 ? h2 : h1;
        const created = await target.post(docs("race"), { writer, round }, { token });
        const id = str(expectJson(created, 201, `write ${writer}/${round}`)["id"], "document id");
        const bookmark = created.headers.get(bookmarkHeader) ?? "";
        ok(bookmark.length > 0, `write ${writer}/${round} carries a bookmark`);
        const read = await reader.get(`${docs("race")}/${id}`, { token, headers: { [bookmarkHeader]: bookmark } });
        const status = read.headers.get(statusHeader) ?? "";
        if (status === "reached") {
          reached++;
        }
        if ((status === "reached" && read.status !== 200) || status === "lost") {
          wrong.push(`${writer}/${round}: ${read.status} ${status}`);
        }
      }
    }));
    ok(wrong.length === 0, `no read said reached without the write, and none said lost (${wrong.join("; ")})`);
    ok(reached > (writers * rounds) / 2, `most reads reached their bookmark (${reached} of ${writers * rounds})`);
  });

  await step("parallel creates and updates on both nodes each carry the bookmark of their own commit, not of a later one", async () => {
    const wrong: string[] = [];
    for (let batch = 0; batch < ownBatches; batch++) {
      const database = `own${batch}`;
      expectJson(await h1.post(`/projects/${project}/databases`, { name: database }, { token }), 201, `create ${database}`);
      expectJson(await h1.post(`/projects/${project}/databases/${database}/collections`, { name: "c", mode: "Schemaless" }, { token }), 201, `create ${database} collection`);
      await waitForCollection(database);
      const marked = [[], []] as const satisfies readonly [Marked[], Marked[]];
      await Promise.all(Array.from({ length: writers * 2 }, async (_, writer) => {
        const http = writer % 2 === 0 ? h1 : h2;
        const mine: Marked[] = writer % 2 === 0 ? marked[0] : marked[1];
        for (let round = 0; round < rounds; round++) {
          const label = `${batch}/${writer}/${round}`;
          const created = await http.post(docs(database), { writer, round }, { token });
          const id = str(expectJson(created, 201, `create ${label}`)["id"], "document id");
          mine.push({ label: `create ${label}`, id, bookmark: created.headers.get(bookmarkHeader) ?? "" });
          const updated = await http.send("PATCH", `${docs(database)}/${id}`, { token, json: { writer: -1 } });
          expectJson(updated, 200, `update ${label}`);
          mine.push({ label: `update ${label}`, id, bookmark: updated.headers.get(bookmarkHeader) ?? "" });
        }
      }));
      wrong.push(...misplaced("gru-1", marked[0], positions(n1.spec.dataDir, database)), ...misplaced("gru-2", marked[1], positions(n2.spec.dataDir, database)));
      expectJson(await h1.send("DELETE", `/projects/${project}/databases/${database}`, { token }), 200, `delete ${database}`);
    }
    ok(wrong.length === 0, `every write carries its own commit (${wrong.length} wrong: ${wrong.slice(0, 5).join("; ")})`);
  });

  await step("a bookmark from another database, a new database or a project change, sent with any later request, is never lost and is reached on the node that made it", async () => {
    expectJson(await h1.post(`/projects/${project}/databases`, { name: "other" }, { token }), 201, "create other");
    expectJson(await h1.post(`/projects/${project}/databases/other/collections`, { name: "c", mode: "Schemaless" }, { token }), 201, "create other collection");
    const written = await h1.post(docs("other"), { from: "other" }, { token });
    expectJson(written, 201, "write in other");
    const created = await h1.post(`/projects/${project}/databases`, { name: "fresh" }, { token });
    expectJson(created, 201, "create fresh");
    const renamed = await h1.send("PATCH", `/projects/${project}`, { token, json: { name: "race_renamed" } });
    expectJson(renamed, 200, "rename project");
    const bookmarks: [string, string][] = [
      ["another database", written.headers.get(bookmarkHeader) ?? ""],
      ["a new database", created.headers.get(bookmarkHeader) ?? ""],
      ["a project change", renamed.headers.get(bookmarkHeader) ?? ""],
    ];
    for (const [label, bookmark] of bookmarks) {
      ok(bookmark.length > 0, `${label} carries a bookmark`);
      for (const [name, http] of [["gru-1", h1], ["gru-2", h2]] as const) {
        const read = await http.get(docs("race"), { token, headers: { [bookmarkHeader]: bookmark } });
        equal(read.status, 200, `${label} read with race on ${name}`);
        equal(read.headers.get(statusHeader), "reached", `${label} read with race on ${name}`);
      }
      for (const [name, http] of [["gru-1", h1], ["gru-2", h2]] as const) {
        for (const [route, target] of [["fresh", `/projects/${project}/databases/fresh/collections`], ["the project", `/projects/${project}`], ["the database list", `/projects/${project}/databases`]] as const) {
          const read = await http.get(target, { token, headers: { [bookmarkHeader]: bookmark } });
          equal(read.status, 200, `${label} pinned on ${route} on ${name}`);
          const status = read.headers.get(statusHeader);
          const elsewhere = name === "gru-2" && status === "timeout";
          ok(status === "reached" || elsewhere, `${label} pinned on ${route} on ${name} is reached, or on the other node at worst not yet (got ${status ?? "none"})`);
        }
      }
    }
  });
}
