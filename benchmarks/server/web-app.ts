import { spawn, spawnSync, type ChildProcess } from "node:child_process";
import fs from "node:fs";
import net from "node:net";
import os from "node:os";
import path from "node:path";
import { parseArgs } from "node:util";
import { brotliDecompressSync, gunzipSync } from "node:zlib";
import { Connection, encodeRequest, header, type Reply, type RequestSpec } from "./lib/client.ts";
import { freePorts } from "./lib/node.ts";
import { Random, words } from "./lib/random.ts";

const { values } = parseArgs({
  options: {
    server: { type: "string", multiple: true, default: [] },
    delay: { type: "string", default: "15" },
    collections: { type: "string", default: "45" },
    documents: { type: "string", default: "20000" },
    writes: { type: "string", default: "150" },
    rounds: { type: "string", default: "1" },
    "sync-ms": { type: "string", default: "0" },
    pauses: { type: "string", default: "2" },
  },
  strict: true,
});

type Row = { readonly ms: number[]; note: string };

const token = "ts_key_web_app_benchmark";
const delayMs = Number(values.delay);
const collectionCount = Number(values.collections);
const documentCount = Number(values.documents);
const writes = Number(values.writes);
const syncMs = Number(values["sync-ms"]);
const pauses = Number(values.pauses);
const work = fs.mkdtempSync(path.join(os.tmpdir(), "ts-web-app-"));
const slowFile = path.join(work, "slow");
const slowLibrary = path.join(work, "slow-sync.so");
if (syncMs > 0 && spawnSync("cc", ["-shared", "-fPIC", "-O2", "-o", slowLibrary, path.join(import.meta.dirname, "slow-sync.c"), "-ldl"], { stdio: "inherit" }).status !== 0) {
  throw new Error("--sync-ms needs a C compiler named cc");
}
const names = Array.from({ length: collectionCount }, (_, i) => `table_${i}`);

function delayedPort(target: number, port: number): Promise<net.Server> {
  const forward = (from: net.Socket, to: net.Socket): void => {
    from.on("data", (chunk) => { setTimeout(() => { if (!to.destroyed) to.write(chunk); }, delayMs); });
    from.on("close", () => { setTimeout(() => to.destroy(), delayMs); });
    from.on("error", () => to.destroy());
  };
  const server = net.createServer({ noDelay: true }, (client) => {
    const upstream = net.connect({ port: target, host: "127.0.0.1", noDelay: true });
    forward(client, upstream);
    forward(upstream, client);
  });
  return new Promise((resolve) => server.listen(port, "127.0.0.1", () => resolve(server)));
}

async function startServer(binary: string, port: number): Promise<{ readonly child: ChildProcess; readonly readyMs: number }> {
  const started = performance.now();
  const child = spawn(binary, ["local", "--port", String(port), "--key", token], { stdio: ["ignore", "ignore", "inherit"], env: { DOTNET_gcServer: "0", DOTNET_TieredPGO: "0", ...process.env, TMPDIR: work, ...(syncMs > 0 ? { LD_PRELOAD: slowLibrary, SLOW_SYNC_FILE: slowFile, SLOW_SYNC_MS: String(syncMs) } : {}) } });
  while (!(await fetch(`http://127.0.0.1:${port}/ready`).then((reply) => reply.ok, () => false))) {
    if (child.exitCode !== null || performance.now() - started > 60_000) throw new Error(`${binary} did not become ready`);
    await Bun.sleep(5);
  }
  return { child, readyMs: performance.now() - started };
}

const makeDocument = (index: number): Record<string, unknown> => {
  const random = new Random(index + 1);
  return { id: `doc_${String(index).padStart(6, "0")}`, title: words(random, 6), text: words(random, 60), status: random.pick(["open", "done", "archived"]), position: index, at: new Date(1_750_000_000_000 + index * 60_000).toISOString() };
};

const decoded = (reply: Reply): Buffer => {
  const encoding = header(reply, "content-encoding");
  return encoding === "br" ? brotliDecompressSync(reply.body) : encoding === "gzip" ? gunzipSync(reply.body) : reply.body;
};

async function measureServer(binary: string, rows: Map<string, Row>): Promise<void> {
  const [port = 0, slowPort = 0] = await freePorts(2);
  const { child, readyMs } = await startServer(binary, port);
  const proxy = await delayedPort(port, slowPort);
  const near = await Connection.open(`http://127.0.0.1:${port}`);
  const far = await Connection.open(`http://127.0.0.1:${slowPort}`);
  const record = (name: string, ms: number, note = ""): void => {
    const row = rows.get(name) ?? { ms: [], note };
    row.ms.push(ms);
    row.note = note;
    rows.set(name, row);
  };
  const send = async (connection: Connection, status: number, spec: RequestSpec): Promise<Reply> => {
    const reply = await connection.send(encodeRequest({ ...spec, token }));
    if (reply.status !== status) throw new Error(`${spec.method} ${spec.path} -> ${reply.status} ${reply.body.toString("utf8", 0, 300)}`);
    return reply;
  };
  const timed = async (name: string, body: () => Promise<string | void>): Promise<void> => {
    const started = performance.now();
    const note = await body();
    record(name, performance.now() - started, note ?? "");
  };
  try {
    record("server ready", readyMs);
    for (let i = 0; i < 10; i++) {
      await timed("create database", async () => { await send(far, 201, { method: "POST", path: "/databases", json: { name: `app_${i}` } }); });
    }
    await timed("list databases", async () => { await send(far, 200, { method: "GET", path: "/databases" }); });
    await timed(`create ${collectionCount} collections, one request each`, async () => {
      for (const name of names) await send(far, 201, { method: "POST", path: "/databases/app_0/collections", json: { name, mode: "Schemaless" } });
    });
    const probe = await near.send(encodeRequest({ method: "POST", path: "/databases/app_1/collections/bulk/create", token, json: { collections: [{ name: "probe" }] } }));
    if (probe.status === 201) {
      await timed(`create ${collectionCount} collections, one request`, async () => {
        await send(far, 201, { method: "POST", path: "/databases/app_2/collections/bulk/create", json: { collections: names.map((name) => ({ name, mode: "Schemaless" })) } });
      });
    }
    for (let from = 0, batch = 0; from < documentCount; from += 200, batch++) {
      const operations = Array.from({ length: Math.min(200, documentCount - from) }, (_, i) => {
        const { id, ...data } = makeDocument(from + i);
        return { op: "Create", collection: names[(from + i) % names.length], id, data };
      });
      await timed("transaction of 200 documents", async () => { await send(batch < 20 ? far : near, 200, { method: "POST", path: "/databases/app_0/transactions", json: { operations } }); });
      if (batch >= 20) rows.get("transaction of 200 documents")?.ms.pop();
    }
    for (let i = 0; i < writes; i++) {
      await timed("write one document", async () => { await send(far, 201, { method: "POST", path: "/databases/app_0/collections/table_0/documents", json: { ...makeDocument(i), id: `one_${i}` } }); });
      await timed("read one document", async () => { await send(far, 200, { method: "GET", path: `/databases/app_0/collections/table_0/documents/one_${i}` }); });
    }
    if (syncMs > 0) fs.writeFileSync(slowFile, "");
    for (let pause = 0; pause < pauses; pause++) {
      await Bun.sleep(9_000);
      for (let database = 0; database < 10; database++) {
        const first = await near.send(encodeRequest({ method: "GET", path: `/databases/app_${database}/collections/pauses`, token }));
        if (first.status === 404) await send(near, 201, { method: "POST", path: `/databases/app_${database}/collections`, json: { name: "pauses" } });
      }
      if (pause === 0) await Bun.sleep(9_000);
      for (let database = 0; database < 10; database++) {
        for (const name of [`first write after a pause${syncMs > 0 ? `, ${syncMs} ms disk sync` : ""}`, `the write right after it${syncMs > 0 ? `, ${syncMs} ms disk sync` : ""}`]) {
          await timed(name, async () => { await send(near, 201, { method: "POST", path: `/databases/app_${database}/collections/pauses/documents`, json: { text: "written after a pause" } }); });
        }
      }
    }
    fs.rmSync(slowFile, { force: true });
    const expected = documentCount + writes;
    const load = (name: string, one: (collection: string, seen: (documents: number, bytes: number) => void, connection: Connection) => Promise<void>, connections: readonly Connection[] = [far]): Promise<void> =>
      timed(`load the whole database, ${name}`, async () => {
        let documents = 0;
        let bytes = 0;
        let requests = 0;
        const queue = [...names];
        await Promise.all(connections.map(async (connection) => {
          for (let collection = queue.shift(); collection !== undefined; collection = queue.shift()) {
            await one(collection, (count, size) => { documents += count; bytes += size; requests++; }, connection);
          }
        }));
        if (documents !== expected) throw new Error(`${name} returned ${documents} documents, expected ${expected}`);
        return `${requests} requests, ${(bytes / 1_048_576).toFixed(1)} MB`;
      });
    for (const [limit, encoding] of [[100, ""], [1000, ""], [1000, "gzip"], [1000, "br"]] as const) {
      await load(`pages of ${limit}${encoding === "" ? "" : `, ${encoding}`}`, async (collection, seen) => {
        for (let cursor = ""; ;) {
          const reply = await send(far, 200, { method: "GET", path: `/databases/app_0/collections/${collection}/documents?limit=${limit}&sort=id&includeTotal=false${cursor === "" ? "" : `&cursor=${encodeURIComponent(cursor)}`}`, headers: encoding === "" ? {} : { "Accept-Encoding": encoding } });
          const page = JSON.parse(decoded(reply).toString("utf8")) as { items: unknown[]; nextCursor?: string };
          seen(page.items.length, reply.body.length);
          if (page.nextCursor === undefined || page.nextCursor === null || page.items.length < limit) return;
          cursor = page.nextCursor;
        }
      });
    }
    const eight = await Promise.all(Array.from({ length: 8 }, () => Connection.open(`http://127.0.0.1:${slowPort}`)));
    for (const [encoding, connections] of [["", [far]], ["gzip", [far]], ["gzip", eight]] as const) {
      await load(`export${encoding === "" ? "" : `, ${encoding}`}${connections.length > 1 ? `, ${connections.length} at a time` : ""}`, async (collection, seen, connection) => {
        const reply = await send(connection, 200, { method: "GET", path: `/databases/app_0/collections/${collection}/export?limit=50000`, headers: encoding === "" ? {} : { "Accept-Encoding": encoding } });
        seen(decoded(reply).toString("utf8").split("\n").filter((line) => line.length > 0).map((line) => JSON.parse(line) as unknown).length, reply.body.length);
      }, connections);
    }
    for (const connection of eight) connection.close();
  } finally {
    near.close();
    far.close();
    proxy.close();
    const exited = new Promise((resolve) => child.once("exit", resolve));
    child.kill("SIGTERM");
    await exited;
  }
}

const at = (sorted: readonly number[], ratio: number): number => sorted[Math.min(sorted.length - 1, Math.max(0, Math.ceil(sorted.length * ratio) - 1))] ?? 0;

const servers = values.server.map((value) => {
  const split = value.indexOf("=");
  if (split < 1) throw new Error("--server takes label=path-to-TerraScale.Server");
  return { label: value.slice(0, split), binary: path.resolve(value.slice(split + 1)) };
});
if (servers.length === 0) throw new Error("pass at least one --server label=path-to-TerraScale.Server");
const results = new Map(servers.map(({ label }) => [label, new Map<string, Row>()]));
for (let round = 0; round < Number(values.rounds); round++) {
  for (const { label, binary } of round % 2 === 0 ? servers : [...servers].reverse()) {
    await measureServer(binary, results.get(label) as Map<string, Row>);
  }
}
fs.rmSync(work, { recursive: true, force: true });
console.log(`${delayMs * 2} ms of network round trip, one connection, milliseconds`);
for (const name of new Set([...results.values()].flatMap((rows) => [...rows.keys()]))) {
  console.log(`\n${name}`);
  for (const [label, rows] of results) {
    const row = rows.get(name);
    if (row !== undefined) {
      const sorted = [...row.ms].sort((a, b) => a - b);
      console.log(`  ${label.padEnd(10)} median ${at(sorted, 0.5).toFixed(1).padStart(8)}  p99 ${at(sorted, 0.99).toFixed(1).padStart(8)}  max ${at(sorted, 1).toFixed(1).padStart(8)}  n ${String(sorted.length).padStart(4)}  ${row.note}`);
    }
  }
}
