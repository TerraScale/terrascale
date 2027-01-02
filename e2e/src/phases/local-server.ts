import { spawn, type ChildProcess } from "node:child_process";
import fs from "node:fs";
import net from "node:net";
import os from "node:os";
import path from "node:path";
import { createClient, defineCollection, field as schemaField } from "../../../sdk/ts/dist/index.js";
import { equal, field, ok } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus, HttpClient } from "../http.ts";
import { changedIds, nextFrame } from "../live-wire.ts";
import { checkBrowserAccess, checkFileLinks, checkSearchOptions } from "./search-and-links.ts";
import { storageMigrationStep } from "./storage-migration.ts";
import type { Step } from "../runner.ts";
import { reservePorts, resolveDotnetRoot, resolveServerBinary, startLimitMs } from "../server.ts";
import { SseStream } from "../sse.ts";

const token = "ts_key_e2e_local_server";
const database = "/databases/localdb";

async function refusedThenReady(port: number, bytes: number): Promise<string[]> {
  const socket = net.connect(port, "127.0.0.1");
  let received = "";
  const closed = new Promise<void>((resolve) => socket.once("close", () => resolve()));
  socket.on("error", () => undefined);
  socket.on("data", (chunk: Buffer) => { received += chunk.toString("latin1"); });
  socket.setTimeout(15_000, () => socket.destroy());
  socket.write(`PUT ${database}/collections/notes/documents/large HTTP/1.1\r\nHost: 127.0.0.1:${port}\r\nAuthorization: Bearer ${token}\r\nContent-Type: application/json\r\nContent-Length: ${bytes}\r\n\r\n`);
  socket.write(Buffer.alloc(bytes, 97));
  socket.write(`GET /ready HTTP/1.1\r\nHost: 127.0.0.1:${port}\r\nConnection: close\r\n\r\n`);
  await closed;
  return [...received.matchAll(/HTTP\/1\.1 (\d{3})/g)].map((match) => match[1] ?? "");
}

export async function localServerPhase(_ctx: Context, step: Step): Promise<void> {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-local-e2e-"));
  const reservation = await reservePorts(1);
  const url = `http://127.0.0.1:${reservation.ports[0]}`;
  const http = new HttpClient(url);
  let child: ChildProcess | undefined;
  let output = "";
  const start = async (args: readonly string[]): Promise<void> => {
    output = "";
    const dotnetRoot = resolveDotnetRoot();
    const started = spawn(resolveServerBinary(), ["local", "--port", String(reservation.ports[0]), "--key", token, ...args], {
      cwd: root,
      env: { ...process.env, ...(dotnetRoot === undefined ? {} : { DOTNET_ROOT: dotnetRoot }), TMPDIR: root, TS_PEERS: "gru=https://unreachable.invalid", TS_PUBLIC_URL: "https://unreachable.invalid" },
      stdio: ["ignore", "pipe", "pipe"],
    });
    child = started;
    started.stdout.on("data", (chunk: Buffer) => { output += chunk.toString("utf8"); });
    started.stderr.on("data", (chunk: Buffer) => { output += chunk.toString("utf8"); });
    const deadline = Date.now() + startLimitMs;
    while (!(await http.get("/ready").then((res) => res.status === 200, () => false))) {
      ok(started.exitCode === null && Date.now() < deadline, `the local server is not ready:\n${output}`);
      await new Promise((resolve) => setTimeout(resolve, 20));
    }
  };
  const stop = async (): Promise<void> => {
    const running = child;
    child = undefined;
    if (running === undefined || running.exitCode !== null) return;
    const exited = new Promise<number | null>((resolve) => running.once("exit", resolve));
    running.kill("SIGTERM");
    equal(await exited, 0, "local server exit code");
  };
  try {
    await step("local server: one command serves the database API with the given key, without plan limits, and removes its temporary data", async () => {
      await start([]);
      expectStatus(await http.get("/databases", { token: "ts_key_not_the_local_one" }), 401, "another key");
      for (const name of ["localdb", ...Array.from({ length: 7 }, (_, i) => `more_${i}`)]) {
        expectStatus(await http.post("/databases", { name }, { token }), 201, `create ${name}`);
      }
      expectStatus(await http.post(`${database}/collections`, { name: "notes", mode: "Schemaless" }, { token }), 201, "create collection");
      equal(await Promise.all(Array.from({ length: 8 }, () => refusedThenReady(reservation.ports[0] ?? 0, 2_621_440))), Array.from({ length: 8 }, () => ["413", "200"]), "a body over the limit is refused with 413 and its connection still answers");
      const stream = await SseStream.open(url, `${database}/live`, { token, json: { queries: { notes: { collection: "notes" } } } });
      await nextFrame(stream, "first frame");
      const written = await http.post(`${database}/transactions`, { operations: [{ op: "Create", collection: "notes", id: "one", data: { text: "a" } }, { op: "Create", collection: "notes", id: "two", data: { text: "b" } }] }, { token });
      expectStatus(written, 200, "transaction");
      const change = (await nextFrame(stream, "change frame")).q["notes"];
      ok(change !== undefined, "the change reaches the live stream");
      equal(changedIds(change), ["one", "two"], "live ids");
      const bookmark = written.headers.get("x-terrascale-bookmark");
      ok(bookmark !== null, "a write returns a bookmark");
      equal(field(expectJson(await http.get(`${database}/collections/notes/documents/two`, { token, headers: { "x-terrascale-bookmark": bookmark } }), 200, "read"), "data.text", "read"), "b", "document");
      equal(expectJson(await http.get(`${database}/collections/none/documents`, { token }), 404, "no collection")["code"], "collection_not_found", "error code");
      const db = createClient({ url, apiKey: token, recoverTransactions: true }).db("localdb");
      const messages = defineCollection({ name: "messages", mode: "hybrid", fields: { text: schemaField.text({ searchable: true }), rev: schemaField.whole() } });
      const tasks = defineCollection({ name: "tasks", mode: "hybrid", fields: { rev: schemaField.whole() } });
      const made = await db.createCollections([messages, tasks], { skipExisting: true });
      ok(made.ok && made.data.created.length === 2, "create collections in one request");
      const existing = await db.createCollections([messages, tasks], { skipExisting: true });
      ok(existing.ok && existing.data.existing.length === 2, "reuse collections");
      for (const [rev, text] of ["initial", "changed", "changed"].entries()) {
        const compact = await db.transaction(tx => {
          tx.upsert(messages, "msg", { text, rev, extra: "ação" });
          tx.upsert(tasks, "task", { rev });
        }, { returnDocuments: false });
        ok(compact.ok && compact.data.results.length === 2 && compact.data.results.every(item => !item.document), "compact transaction");
      }
      const rollback = await db.transaction(tx => {
        tx.upsert(messages, "msg", { text: "rollback", rev: 3 });
        tx.upsert("tasks", "task", { rev: "invalid" });
      });
      ok(!rollback.ok, "invalid batch rejected");
      const found = await db.collection(messages).search("changed");
      const gone = await db.collection(messages).search("initial");
      ok(found.ok && found.data.items[0]?.data.rev === 2 && gone.ok && gone.data.items.length === 0, "search follows committed replacements");
      const exported: string[] = [];
      for await (const item of db.streamDocuments({ pageSize: 2 })) {
        ok(item.ok, "read a complete database export");
        exported.push(item.data.collection + "/" + item.data.id);
        if (item.data.collection === "messages") equal(item.data.data["extra"], "ação", "export retained extra field");
      }
      equal(exported, ["messages/msg", "notes/one", "notes/two", "tasks/task"], "database export across cursor boundaries");
      const strict = await db.createCollections([{ name: "uncommitted", mode: "Schemaless" }, messages]);
      ok(!strict.ok && strict.error.status === 409, "bulk conflict");
      const partial = await db.createCollections([messages, { name: "uncommitted", mode: "Schemaless" }], { skipExisting: true });
      ok(partial.ok && partial.data.created.length === 1 && partial.data.existing.length === 1, "bulk conflict was atomic");
      const mixed = await db.transaction(tx => {
        tx.upsert(messages, "mixed", { text: "saved", rev: 1 });
        tx.delete(tasks, "task");
        tx.delete(tasks, "absent", { ifExists: true });
      }, { returnDocuments: false });
      ok(mixed.ok, "compact mixed batch");
      equal(mixed.data.results.map(item => [item.id, item.missing ?? false, item.document]), [
        ["mixed", false, undefined], ["task", false, undefined], ["absent", true, undefined],
      ], "ordered acknowledgements for existing and absent deletes");
      const version = mixed.data.results[0]?.updatedAt;
      ok(version, "compact write returns a version");
      const guarded = await db.transaction(tx => {
        tx.update(messages, "mixed", { rev: 2 }, { ifUpdatedAt: version });
      }, { returnDocuments: false });
      ok(guarded.ok && guarded.data.results[0]?.updatedAt, "guarded update");
      const stale = await db.transaction(tx => {
        tx.update(messages, "mixed", { rev: 3 }, { ifUpdatedAt: guarded.data.results[0]?.updatedAt });
        tx.delete(messages, "mixed", { ifUpdatedAt: version });
      });
      ok(!stale.ok && stale.error.status === 412, "stale delete rejects the batch");
      const besideCheck = await db.transaction(tx => {
        tx.check(messages, "mixed", guarded.data.results[0]?.updatedAt ?? "").upsert(messages, "beside", { text: "checked", rev: 1 });
      }, { returnDocuments: false });
      ok(besideCheck.ok && besideCheck.data.results.map(item => item.op).join() === "Check,Upsert", "a write next to a check");
      const outdated = await db.transaction(tx => { tx.delete(messages, "beside").check(messages, "mixed", version); });
      ok(!outdated.ok && outdated.error.status === 412 && outdated.error.operation?.index === 1, "an outdated check rejects the batch");
      const preserved = await db.collection(messages).get("mixed");
      ok(preserved.ok && preserved.data.data.rev === 2, "stale batch leaves the document intact");
      const regional = "http://127.0.0.1:1";
      const routes: string[] = [];
      const recovering = createClient({ url, apiKey: token, regionUrls: { gru: regional }, fetch: async (input, init) => {
        const origin = new URL(input).origin;
        routes.push(origin);
        if (origin === regional) throw Object.assign(new Error("connection reset"), { code: "ECONNRESET" });
        const response = await fetch(input, init);
        response.headers.set("x-terrascale-regions", "gru");
        return response;
      } }).db("localdb").collection(messages);
      const before = await recovering.get("mixed");
      ok(before.ok, "learn the regional route");
      const reset = await recovering.upsert("mixed", { rev: 3 }, { expectedUpdatedAt: before.data.updatedAt });
      ok(!reset.ok && reset.error.outcomeUnknown && !reset.error.retryable, "regional reset requires reconciliation");
      ok(reset.error.responseHeadersReceived === false && (reset.error.elapsedMs ?? -1) >= 0, "reset before headers has attempt timing");
      equal(reset.error.originHost, "127.0.0.1", "transport diagnostics omit credentials, port, path and query");
      const checked = await recovering.get("mixed", { cache: "no-store" });
      ok(checked.ok && checked.data.updatedAt === before.data.updatedAt, "verify the prior version before writing");
      const recovered = await recovering.upsert("mixed", { rev: 3 }, { expectedUpdatedAt: checked.data.updatedAt });
      ok(recovered.ok, "a recovery read cannot immediately pin the failed origin again");
      equal(routes, [url, regional, url, url], "one attempt per guarded write");
      let sent = 0;
      const interrupted = createClient({ url, apiKey: token, fetch: async (input, init) => {
        sent++;
        equal(init?.keepalive, false, "Bun sends a one-shot transaction on a fresh connection");
        const response = await fetch(input, init);
        equal(response.status, 200, "mixed write committed");
        await response.text();
        return new Response('{"results":[');
      } }).db("localdb");
      const uncertain = await interrupted.transaction(tx => {
        tx.upsert(tasks, "restored", { rev: 4 });
        tx.delete(messages, "mixed");
      }, { returnDocuments: false });
      ok(!uncertain.ok && uncertain.error.outcomeUnknown === true && uncertain.error.retryable === false, "truncated acknowledgement needs reconciliation");
      equal(sent, 1, "no blind retry");
      ok((await db.collection(tasks).get("restored")).ok, "the interrupted write reached storage");
      const upserts = (prefix: string, count: number, bytes = 1) => Array.from({ length: count }, (_, i) => ({ op: "Upsert" as const, collection: "tasks", id: `${prefix}${i}`, data: { rev: i, pad: "p".repeat(bytes) } }));
      const prepare = async (operations: object[]) => {
        const res = await http.post(`${database}/transactions`, { operations: [], prepare: operations }, { token });
        return [res.status, field(res.body, "code", "prepare")];
      };
      equal(expectJson(await http.post(`${database}/transactions`, { operations: [], prepare: upserts("p", 250) }, { token }), 200, "prepare 250")["code"], undefined, "250 upserts can be prepared");
      equal(await prepare(upserts("p", 251)), [400, "validation_error"], "more than 250 operations cannot be prepared");
      equal(await prepare(upserts("p", 200, 11_000)), [413, "payload_too_large"], "more than 2 MiB cannot be prepared");
      const steps: string[] = [];
      const counting = createClient({ url, apiKey: token, recoverTransactions: true, fetch: (input, init) => {
        const body = typeof init?.body === "string" ? init.body : "";
        steps.push(body.includes('"prepare"') ? "prepare" : body.includes('"commitTicket"') ? "commit" : "direct");
        return fetch(input, init);
      } }).db("localdb");
      for (const [operations, expected] of [[upserts("s", 250), ["prepare", "commit"]], [upserts("m", 251), ["direct"]], [upserts("b", 200, 11_000), ["direct"]]] as const) {
        steps.length = 0;
        const result = await counting.runTransaction({ operations });
        ok(result.ok && result.data.results.length === operations.length, "the SDK saves small and large upserts");
        equal(steps, [...expected], `${operations.length} upserts are sent in the right number of requests`);
      }
      expectStatus(await http.post(`${database}/transactions`, { operations: [...upserts("s", 250), ...upserts("m", 251), ...upserts("b", 200)].map(({ id }) => ({ op: "Delete", collection: "tasks", id })) }, { token }), 200, "remove them again");
      for (const fault of ["before", "lost", "newer"]) {
        let attempts = 0;
        let committed: unknown;
        let bookmark: string | null = null;
        const client = createClient({
          url, apiKey: token, recoverTransactions: true,
          fetch: async (input, init) => {
            if (typeof init?.body !== "string" || !init.body.includes('"commitTicket"') || ++attempts > 1) return fetch(input, init);
            if (fault !== "before") {
              const response = await fetch(input, init);
              equal(response.status, 200, "first commit");
              bookmark = response.headers.get("x-terrascale-bookmark");
              committed = await response.json();
              if (fault === "newer") {
                expectStatus(await http.post(`${database}/transactions`, { operations: [{ op: "Upsert", collection: "messages", id: fault, data: { text: "new" } }] }, { token }), 200, "concurrent write");
              }
            }
            throw Object.assign(new Error("connection reset"), { code: "ECONNRESET" });
          },
        });
        const result = await client.db("localdb").transaction(tx => { tx.upsert("messages", fault, { text: "original" }); });
        ok(result.ok, "recover " + fault);
        equal(attempts, 2, "one recovery attempt");
        if (committed !== undefined && result.ok) {
          equal(result.data, committed, "same committed response");
          ok(bookmark !== null, "original bookmark");
          equal(client.bookmark, bookmark, "recovered bookmark");
        }
        const stored = expectJson(await http.get(`${database}/collections/messages/documents/${fault}`, { token }), 200, "stored upsert");
        equal(field(stored, "data.text", "stored"), fault === "newer" ? "new" : "original", "preserve later writes");
        if (result.ok && fault !== "newer") equal(stored["updatedAt"], result.data.results[0]?.document?.updatedAt, "no second write");
      }
      const transactions = database + "/transactions";
      const upsert = { op: "Upsert", collection: "messages", id: "guarded", data: { text: "old" } };
      const ticket = expectJson(await http.post(transactions, { operations: [], prepare: [upsert] }, { token }), 200, "prepare")["commitTicket"];
      expectStatus(await http.post(transactions, { operations: [{ ...upsert, data: { text: "latest" } }] }, { token }), 200, "insert before commit");
      const commit = { operations: [], commitTicket: ticket };
      expectStatus(await http.post("/databases/more_0/transactions", commit, { token }), 409, "ticket scoped to database");
      equal(expectJson(await http.post(transactions, commit, { token }), 409, "stale commit")["code"], "transaction_conflict", "detect newer version");
      equal(field(expectJson(await http.get(`${database}/collections/messages/documents/guarded`, { token }), 200, "version"), "data.text", "version"), "latest", "preserve concurrent insert");
      await stop();
      equal(fs.readdirSync(root).filter((name) => name.startsWith("terrascale-local-")), [], "temporary data after the end");
    });
    await step("local server: search for any word, word forms, ids only and with a vector", async () => {
      await start([]);
      await checkSearchOptions(http, token, "/databases");
    });
    await step("local server: pages of other websites reach data, queues and channels with a token, and nothing else", async () => {
      await checkBrowserAccess(http, token, "/databases");
    });
    await step("local server: signed links for browsers, copies on the server and If-Match", async () => {
      await checkFileLinks(http, token);
      await stop();
    });
    await step("local server: --data keeps the data and the key for the next start", async () => {
      const data = path.join(root, "kept");
      await start(["--data", data]);
      expectStatus(await http.post("/databases", { name: "localdb" }, { token }), 201, "create database");
      await stop();
      await start(["--data", data]);
      expectStatus(await http.get(database, { token }), 200, "database after a restart");
      await stop();
    });
    await storageMigrationStep(step);
  } finally {
    child?.kill("SIGKILL");
    await reservation.release();
    fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
}
