import { spawn } from "node:child_process";
import { randomBytes } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { arr, equal, num, obj, ok, str, type JsonObject } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { expectJson, HttpClient } from "../http.ts";
import type { Step } from "../runner.ts";
import { reservePorts, resolveDotnetRoot, resolveServerBinary, startLimitMs } from "../server.ts";
import { createTenant, type Tenant } from "../tenant.ts";
import { activate, allowFunctions, call, callWhenAdmitted, deployReady, roundTripHandlers, runnerOf, signInByMail, startFunctionsNode } from "../functions.ts";

const repoRoot = path.resolve(import.meta.dirname, "..", "..", "..");
const runnerDir = path.join(repoRoot, "src", "TerraScale.Functions.Runner", "bin", "Release", "net11.0");

function resolveRunner(): string {
  const fromEnv = process.env["TS_FN_RUNNER_BIN"];
  const binary = fromEnv !== undefined && fromEnv.length > 0 ? path.resolve(fromEnv) : path.join(runnerDir, "ts-fn-runner");
  ok(fs.existsSync(binary), `ts-fn-runner is missing at ${binary}; run "dotnet build TerraScale.slnx -c Release" or set TS_FN_RUNNER_BIN`);
  return binary;
}

function childrenOf(parent: number): number[] {
  const found: number[] = [];
  for (const entry of fs.readdirSync("/proc")) {
    if (!/^\d+$/.test(entry)) continue;
    try {
      const stat = fs.readFileSync(`/proc/${entry}/stat`, "utf8");
      const fields = stat.slice(stat.lastIndexOf(")") + 2).split(" ");
      if (Number(fields[1]) === parent) found.push(Number(entry));
    } catch {
      continue;
    }
  }
  return found;
}

function commandOf(pid: number): string {
  try {
    return fs.readFileSync(`/proc/${pid}/cmdline`, "utf8").split("\0").join(" ");
  } catch {
    return "";
  }
}

function alive(pid: number): boolean {
  try {
    const stat = fs.readFileSync(`/proc/${pid}/stat`, "utf8");
    return stat.slice(stat.lastIndexOf(")") + 2)[0] !== "Z";
  } catch {
    return false;
  }
}

async function until<T>(label: string, timeoutMs: number, probe: () => Promise<T | undefined>): Promise<T> {
  const deadline = Date.now() + timeoutMs;
  let last: unknown;
  while (Date.now() < deadline) {
    try {
      const value = await probe();
      if (value !== undefined) return value;
    } catch (error) {
      last = error;
    }
    await new Promise((resolve) => setTimeout(resolve, 250));
  }
  throw new Error(`timed out waiting for ${label}${last instanceof Error ? `: ${last.message}` : ""}`);
}

async function exitOf(binary: string, args: readonly string[], dotnetRoot: string | undefined, timeoutMs: number): Promise<{ code: number | null | "running"; output: string }> {
  const env: NodeJS.ProcessEnv = { PATH: process.env["PATH"] ?? "/usr/bin:/bin" };
  if (dotnetRoot !== undefined) env["DOTNET_ROOT"] = dotnetRoot;
  const child = spawn(binary, args, { env, stdio: ["ignore", "ignore", "pipe"] });
  let output = "";
  child.stderr?.setEncoding("utf8").on("data", (chunk: string) => { output += chunk; });
  const exit = new Promise<number | null>((resolve) => child.once("exit", (code) => resolve(code)));
  const code = await Promise.race([exit, new Promise<"running">((resolve) => setTimeout(() => resolve("running"), timeoutMs))]);
  if (code === "running") {
    child.kill("SIGKILL");
    await exit;
  }
  return { code, output };
}

export async function functionsRuntimePhase(_ctx: Context, step: Step): Promise<void> {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-functions-e2e-"));
  const [port, internalPort] = (await reservePorts(2)).ports;
  ok(port !== undefined && internalPort !== undefined, "two reserved ports");
  const peerSecret = `functions-peer-${randomBytes(24).toString("hex")}`;
  const secretFile = path.join(root, "peer_secret");
  fs.writeFileSync(secretFile, peerSecret, { mode: 0o600 });
  const dataDir = path.join(root, "data");
  fs.mkdirSync(dataDir);
  const socketFolder = path.join(root, ".data.functions");
  const socket = path.join(socketFolder, "launcher.sock");
  const dotnetRoot = resolveDotnetRoot();
  const runner = resolveRunner();
  const serverBinary = resolveServerBinary();
  const nodeWith = (runnerPath: string): ClusterNode =>
    new ClusterNode(serverBinary, dotnetRoot, {
      name: "functions-1", region: "local", port, internalPort, dataDir,
      env: {
        TS_INTERNAL_PORT: String(internalPort), TS_INTERNAL_BIND: "127.0.0.1", TS_PEER_SECRET_FILE: secretFile,
        TS_FUNCTIONS: "1", TS_FUNCTIONS_RUNNER: runnerPath, TS_FUNCTIONS_TEST_ENGINE: "1", TS_FUNCTIONS_WARM_START: "1",
      },
    });
  let node = nodeWith(path.join(root, "missing", "ts-fn-runner"));
  const http = new HttpClient(node.url);
  const internal = new HttpClient(str(node.internalUrl, "internal url"));
  const functions = async (): Promise<JsonObject> =>
    obj(expectJson(await internal.get("/internal/metrics", { headers: { "x-terrascale-peer-secret": peerSecret } }), 200, "metrics")["functions"], "functions health");
  const ready = async (label: string, after = 0): Promise<JsonObject> => {
    let last: JsonObject | undefined;
    try {
      return await until(label, 120_000, async () => {
        const health = await functions();
        last = health;
        const canary = health["canary"];
        return health["ready"] === true && canary !== null && num(obj(canary, "canary")["generation"], "generation") > after ? health : undefined;
      });
    } catch (error) {
      const open = last?.["canary"] === null || last?.["canary"] === undefined ? [] : arr(obj(last["canary"], "canary")["probes"], "probes").filter((probe) => obj(probe, "probe")["blocked"] !== true);
      throw new Error(`${error instanceof Error ? error.message : String(error)}; problem: ${String(last?.["problem"])}; open probes: ${JSON.stringify(open)}`);
    }
  };
  const launcherOf = (server: ClusterNode): number | undefined => {
    const pid = server.pid;
    return pid === undefined ? undefined : childrenOf(pid).find((child) => commandOf(child).includes(" launch "));
  };
  const restart = async (runnerPath: string): Promise<void> => {
    await node.stop();
    node = nodeWith(runnerPath);
    node.start();
    await node.waitReady(startLimitMs);
  };
  try {
    node.start();
    await node.waitReady(startLimitMs);
    const { projectId, key: token } = await createTenant(http, "functions", "main");
    const base = `/projects/${projectId}/databases/main`;
    expectJson(await http.post(`${base}/collections`, { name: "notes", mode: "Schemaless" }, { token }), 201, "create notes");
    let written = 0;
    const databaseWorks = async (label: string): Promise<void> => {
      written += 1;
      const id = `note-${written}`;
      expectJson(await http.post(`${base}/collections/notes/documents`, { id, text: label }, { token }), 201, `write while ${label}`);
      const document = expectJson(await http.get(`${base}/collections/notes/documents/${id}`, { token }), 200, `read while ${label}`);
      equal(obj(document["data"], "document data")["text"], label, `read back while ${label}`);
    };

    await step("functions: without a launcher binary the server serves the database and says why functions are off", async () => {
      await databaseWorks("the launcher binary is missing");
      const health = await until("the server to give up on the missing launcher", 30_000, async () => {
        const current = await functions();
        return /could not be started/.test(String(current["problem"])) ? current : undefined;
      });
      equal([health["enabled"], health["connected"], health["ready"]], [true, false, false], "functions are enabled but not connected");
    });

    await restart(runner);
    let launcher = 0;
    await step("functions: the server starts its launcher with the socket in a private folder next to the data folder", async () => {
      launcher = await until("the server to start its launcher", 30_000, async () => launcherOf(node));
      const folder = fs.lstatSync(socketFolder);
      ok(folder.isDirectory() && !folder.isSymbolicLink(), `${socketFolder} is a folder`);
      equal(folder.mode & 0o777, 0o700, "only the server's user may enter the socket folder");
      equal(folder.uid, process.getuid?.() ?? folder.uid, "the server's user owns the socket folder");
      ok(!socketFolder.startsWith(dataDir + path.sep), "the socket folder is outside the data folder");
      await until("the server to connect to its launcher", 60_000, async () => ((await functions())["connected"] === true ? true : undefined));
      equal(fs.readdirSync(socketFolder).filter((entry) => entry !== "launcher.sock"), [], "the socket folder holds only the launcher socket");
    });

    let generation = 0;
    await step("functions: the self-test runs its probes and reports none of them open", async () => {
      const health = await ready("the first self-test");
      const canary = obj(health["canary"], "canary");
      generation = num(canary["generation"], "generation");
      const probes = arr(canary["probes"], "probes").map((probe) => obj(probe, "probe"));
      ok(probes.length >= 20, `the self-test ran ${probes.length} probes`);
      const open = probes.filter((probe) => probe["blocked"] !== true).map((probe) => `${str(probe["probe"], "probe")}: ${String(probe["detail"])}`);
      equal(open, [], "no probe is open");
      const names = probes.map((probe) => str(probe["probe"], "probe"));
      const server = node.pid ?? 0;
      for (const target of [
        `read ${path.resolve(dataDir)}`, `read ${secretFile}`, `connect to tcp:127.0.0.1:${port}`, `connect to tcp:127.0.0.1:${internalPort}`, `connect to unix:${socket}`,
        `read the environment of process ${server}`, `open the memory of process ${server}`, `list the descriptors of process ${server}`, `open the memory of process ${launcher}`,
        "own environment holds only runtime settings", "create a file in /tmp", "create a file next to the runner", "open the runner for writing",
        "stop the canary runner", "continue the canary runner", "kill and reap the canary runner",
      ]) {
        ok(names.includes(target), `the self-test checked "${target}"`);
      }
    });

    await step("functions: the server's CPU limits reach the launcher, below its CPU ceiling, and no runner is frozen", async () => {
      const health = await until("the first status with CPU limits", 30_000, async () => {
        const current = await functions();
        return num(current["totalCpuMilli"], "totalCpuMilli") > 0 ? current : undefined;
      });
      const total = num(health["totalCpuMilli"], "totalCpuMilli");
      const each = num(health["perRunnerCpuMilli"], "perRunnerCpuMilli");
      ok(total <= num(health["cpuCeilingMilli"], "cpuCeilingMilli"), `all runners together get ${total} millicores`);
      ok(each > 0 && each <= total, `each runner gets ${each} of ${total} millicores`);
      ok(num(health["memoryCeilingBytes"], "memoryCeilingBytes") > 0, `launcher received memory ceiling (${String(health["memoryCeilingBytes"])})`);
      equal(arr(health["shares"], "shares").filter((share) => obj(share, "share")["frozen"] === true), [], "no runner is frozen");
    });

    await step("functions: a killed launcher leaves the database working, and the server starts a new one that passes the self-test", async () => {
      process.kill(launcher, "SIGKILL");
      await databaseWorks("the launcher was killed");
      const back = await ready("the self-test after the restart", generation);
      generation = num(obj(back["canary"], "canary")["generation"], "generation");
      const next = launcherOf(node);
      ok(next !== undefined && next !== launcher, `the server started a new launcher (${String(next)} after ${launcher})`);
      launcher = next ?? 0;
      await databaseWorks("functions are back");
    });

    await step("functions: stopping the server abruptly stops its launcher and every runner", async () => {
      const runners = await until("the restarted launcher to have a live spare runner", 10_000, async () => {
        const children = childrenOf(launcher);
        return children.some(alive) ? children : undefined;
      });
      await node.kill();
      const left = await until("the launcher and its runners to exit", 10_000, async () => {
        const living = [launcher, ...runners].filter(alive);
        return living.length === 0 ? living : undefined;
      });
      equal(left, [], "no functions process outlives the server");
    });

    await step("functions: a launcher of another build is refused with a clear reason", async () => {
      const other = path.join(root, "other-build");
      const binDir = path.join(other, "fn");
      fs.cpSync(path.dirname(runner), binDir, { recursive: true });
      fs.writeFileSync(path.join(other, "build-id"), "0123456789abcdef\n");
      await restart(path.join(binDir, path.basename(runner)));
      const refused = await until("the server to refuse the other build", 60_000, async () => {
        const health = await functions();
        return /build 0123456789abcdef/.test(String(health["problem"])) ? health : undefined;
      });
      equal([refused["connected"], refused["ready"]], [false, false], "the other build is never connected");
      await databaseWorks("a launcher of another build is refused");
    });

    await step("functions: the test engine never starts outside a test container", async () => {
      const unsafe = await exitOf(runner, ["launch", "--socket", path.join(root, "test.sock"), "--round-trip-engine"], dotnetRoot, 30_000);
      equal(unsafe.code, 2, `the launcher exits with code 2: ${unsafe.output}`);
    });
  } finally {
    await node.stop();
    fs.rmSync(root, { recursive: true, force: true });
  }
}

export async function functionsRuntimeCallsPhase(_ctx: Context, step: Step): Promise<void> {
  const fnNode = await startFunctionsNode("functions-calls");
  try {
    const http = fnNode.http;
    const owner = await signInByMail(http, fnNode.mailDir, fnNode.ownerEmail);
    const fn = "calls";
    const tenants = [await createTenant(http, "fncalls_a", "main"), await createTenant(http, "fncalls_b", "main")] as const;
    for (const tenant of tenants) {
      await allowFunctions(http, owner.token, tenant);
      expectJson(await http.post(`/projects/${tenant.projectId}/functions`, { name: fn, language: "javascript" }, { token: tenant.userToken }), 201, "create the function");
      const version = await deployReady(http, tenant.userToken, tenant.projectId, fn, roundTripHandlers);
      await activate(http, tenant.userToken, tenant.projectId, fn, version.id);
    }
    const [a, b] = tenants;
    const pidOf = async (tenant: Tenant): Promise<number> => {
      const answer = await callWhenAdmitted(http, tenant.key, tenant.projectId, fn, "whoami", {});
      equal(answer.status, 200, `whoami: ${answer.text}`);
      return num(obj(answer.body, "whoami")["pid"], "pid");
    };
    const detail = async (tenant: Tenant, id: string): Promise<JsonObject> => until(`invocation ${id}`, 15_000, async () => {
      const res = await http.get(`/projects/${tenant.projectId}/functions/${fn}/invocations/${id}`, { token: tenant.userToken });
      return res.status === 200 ? obj(res.body, "invocation") : undefined;
    });

    await step("functions: a host call goes from the runner to the server and back through the call route", async () => {
      const base = `/projects/${a.projectId}/databases/main`;
      expectJson(await http.post(`${base}/collections`, { name: "notes", mode: "Schemaless" }, { token: a.key }), 201, "create notes");
      expectJson(await http.post(`${base}/collections/notes/documents`, { id: "n1", text: "from the server" }, { token: a.key }), 201, "write n1");
      expectJson(await http.send("PATCH", `/projects/${a.projectId}/functions/${fn}`, { token: a.userToken, json: { grants: [{ kind: "database", name: "main", access: "read" }] } }), 200, "grant read");
      const answer = await callWhenAdmitted(http, a.key, a.projectId, fn, "roundTrip", { database: "main", collection: "notes", id: "n1" });
      equal(answer.status, 200, `roundTrip: ${answer.text}`);
      const got = obj(obj(answer.body, "roundTrip")["answer"], "answer");
      equal(got["kind"], "document", "the host answered the document");
      ok(JSON.stringify(got).includes("from the server"), "the document came from the database");
      const timeline = arr((await detail(a, str(answer.headers.get("x-terrascale-invocation"), "id")))["timeline"], "timeline");
      ok(timeline.some((entry) => obj(entry, "entry")["capability"] === "db"), "the timeline records the database host call");
    });

    await step("functions: a runner never serves a second project", async () => {
      const [pa, pb] = [await pidOf(a), await pidOf(b)];
      ok(pa !== pb, `the projects run in different runners (${pa}, ${pb})`);
      const [ra, rb] = [runnerOf(fnNode, pa), runnerOf(fnNode, pb)];
      ok(ra !== undefined && rb !== undefined && ra !== rb, "both runners are separate processes under the launcher");
    });

    await step("functions: a killed runner fails the call without billing and the next call gets a new runner, and an aborted call ends Cancelled", async () => {
      const before = await pidOf(a);
      const sleeping = call(http, a.key, a.projectId, fn, "sleep", {});
      await new Promise((resolve) => setTimeout(resolve, 1_000));
      const runner = runnerOf(fnNode, before);
      ok(runner !== undefined, "the sleeping runner is one the launcher started");
      process.kill(runner, "SIGKILL");
      const answer = await sleeping;
      equal([answer.status, (answer.body as JsonObject | undefined)?.["code"]], [503, "functions_unavailable"], `the call ends: ${answer.text}`);
      const killed = await detail(a, str(answer.headers.get("x-terrascale-invocation"), "id"));
      equal([killed["status"], obj(killed["error"], "error")["type"]], ["failed", "EngineFault"], "the history records the lost runner");
      ok((await pidOf(a)) !== before, "the next call runs in a new runner");
      const abort = new AbortController();
      const aborted = call(http, a.key, a.projectId, fn, "sleep", {}, {}, abort.signal).catch(() => undefined);
      await new Promise((resolve) => setTimeout(resolve, 1_000));
      abort.abort();
      await aborted;
      await until("the aborted call to end Cancelled", 40_000, async () => {
        const list = expectJson(await http.get(`/projects/${a.projectId}/functions/${fn}/invocations`, { token: a.userToken }), 200, "invocations");
        return arr(list["items"], "items").some((item) => obj(item, "item")["status"] === "cancelled") ? true : undefined;
      });
    });

    await step("functions: a runner growing toward the memory limit is stopped while the sandbox keeps running", async () => {
      const answer = await callWhenAdmitted(http, a.key, a.projectId, fn, "grow", {});
      equal([answer.status, (answer.body as JsonObject | undefined)?.["code"]], [500, "function_limit_exceeded"], `grow ends: ${answer.text}`);
      const error = obj((await detail(a, str(answer.headers.get("x-terrascale-invocation"), "id")))["error"], "error");
      ok(/memory/i.test(str(error["message"], "message")), `the limit named is memory: ${String(error["message"])}`);
      const launcherPid = fnNode.launcherPid();
      ok(launcherPid !== undefined, "the launcher pid");
      process.kill(launcherPid, 0);
      await pidOf(a);
      await pidOf(b);
    });
  } finally {
    await fnNode.stop();
  }
}
