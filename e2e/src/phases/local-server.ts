import { spawn, type ChildProcess } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { equal, field, ok } from "../assert.ts";
import type { Context } from "../context.ts";
import { expectJson, expectStatus, HttpClient } from "../http.ts";
import { changedIds, nextFrame } from "../live-wire.ts";
import type { Step } from "../runner.ts";
import { reservePorts, resolveDotnetRoot, resolveServerBinary, startLimitMs } from "../server.ts";
import { SseStream } from "../sse.ts";

const token = "ts_key_e2e_local_server";
const database = "/databases/localdb";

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
      await stop();
      equal(fs.readdirSync(root).filter((name) => name.startsWith("terrascale-local-")), [], "temporary data after the end");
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
  } finally {
    child?.kill("SIGKILL");
    await reservation.release();
    fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
}
