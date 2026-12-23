import { spawn, type ChildProcess } from "node:child_process";
import { randomBytes } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { arr, equal, num, obj, ok, str, type JsonObject } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { expectJson, HttpClient } from "../http.ts";
import type { Step } from "../runner.ts";
import { reservePorts, resolveDotnetRoot, resolveServerBinary } from "../server.ts";
import { createTenant } from "../tenant.ts";

const repoRoot = path.resolve(import.meta.dirname, "..", "..", "..");
const runnerDir = path.join(repoRoot, "src", "TerraScale.Functions.Runner", "bin", "Release", "net11.0");

function resolveRunner(): string {
  const fromEnv = process.env["TS_FN_RUNNER_BIN"];
  const binary = fromEnv !== undefined && fromEnv.length > 0 ? path.resolve(fromEnv) : path.join(runnerDir, "ts-fn-runner");
  ok(fs.existsSync(binary), `ts-fn-runner is missing at ${binary}; run "dotnet build TerraScale.slnx -c Release" or set TS_FN_RUNNER_BIN`);
  return binary;
}

class Launcher {
  readonly output: string[] = [];
  #child: ChildProcess | undefined;
  #exit: Promise<number | null> | undefined;

  readonly binary: string;
  readonly args: readonly string[];
  readonly dotnetRoot: string | undefined;

  constructor(binary: string, args: readonly string[], dotnetRoot: string | undefined) {
    this.binary = binary;
    this.args = args;
    this.dotnetRoot = dotnetRoot;
  }

  start(): void {
    const env: NodeJS.ProcessEnv = { PATH: process.env["PATH"] ?? "/usr/bin:/bin" };
    if (this.dotnetRoot !== undefined) env["DOTNET_ROOT"] = this.dotnetRoot;
    const child = spawn(this.binary, ["launch", ...this.args], { env, stdio: ["ignore", "ignore", "pipe"] });
    child.stderr?.setEncoding("utf8").on("data", (chunk: string) => this.output.push(...chunk.split("\n").filter((line) => line.length > 0)));
    this.#exit = new Promise((resolve) => child.once("exit", (code) => resolve(code)));
    this.#child = child;
  }

  async exitCode(timeoutMs: number): Promise<number | null | "running"> {
    const exit = this.#exit;
    if (exit === undefined) return null;
    return Promise.race([exit, new Promise<"running">((resolve) => setTimeout(() => resolve("running"), timeoutMs))]);
  }

  async kill(): Promise<void> {
    const child = this.#child;
    if (child === undefined || child.exitCode !== null || child.signalCode !== null) return;
    child.kill("SIGKILL");
    await this.#exit;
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

export async function functionsRuntimePhase(_ctx: Context, step: Step): Promise<void> {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-functions-e2e-"));
  const socketDir = path.join(root, "fn");
  fs.mkdirSync(socketDir, { mode: 0o750 });
  const socket = path.join(socketDir, "launcher.sock");
  const [port, internalPort] = (await reservePorts(2)).ports;
  ok(port !== undefined && internalPort !== undefined, "two reserved ports");
  const peerSecret = `functions-peer-${randomBytes(24).toString("hex")}`;
  const secretFile = path.join(root, "peer_secret");
  fs.writeFileSync(secretFile, peerSecret, { mode: 0o600 });
  const dataDir = path.join(root, "data");
  fs.mkdirSync(dataDir);
  const dotnetRoot = resolveDotnetRoot();
  const runner = resolveRunner();
  const uid = process.getuid?.() ?? 0;
  const node = new ClusterNode(resolveServerBinary(), dotnetRoot, {
    name: "functions-1", region: "local", port, internalPort, dataDir,
    env: {
      TS_INTERNAL_PORT: String(internalPort), TS_INTERNAL_BIND: "127.0.0.1", TS_PEER_SECRET_FILE: secretFile,
      TS_FUNCTIONS: "1", TS_FUNCTIONS_SOCKET: socket, TS_FUNCTIONS_SOCKET_UID: String(uid),
    },
  });
  const http = new HttpClient(node.url);
  const internal = new HttpClient(str(node.internalUrl, "internal url"));
  const functions = async (): Promise<JsonObject> =>
    obj(expectJson(await internal.get("/internal/metrics", { headers: { "x-terrascale-peer-secret": peerSecret } }), 200, "metrics")["functions"], "functions health");
  const launcherArgs = ["--isolation", "runc", "--socket", socket, "--round-trip-engine", "--test-container", "--spares", "1"];
  const launchers: Launcher[] = [];
  const launch = (binary = runner, extra: readonly string[] = launcherArgs): Launcher => {
    const launcher = new Launcher(binary, extra, dotnetRoot);
    launchers.push(launcher);
    launcher.start();
    return launcher;
  };
  const ready = async (label: string, after = 0): Promise<JsonObject> =>
    until(label, 120_000, async () => {
      const health = await functions();
      const canary = health["canary"];
      return health["ready"] === true && canary !== null && num(obj(canary, "canary")["generation"], "generation") > after ? health : undefined;
    });
  try {
    node.start();
    await node.waitReady(60_000);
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

    await step("functions: the server serves the database without the functions container and says why functions are off", async () => {
      await databaseWorks("the functions container is missing");
      const health = await functions();
      equal([health["enabled"], health["connected"], health["ready"]], [true, false, false], "functions are enabled but not connected");
      ok(/not reachable|does not exist yet/.test(str(health["problem"], "problem")), `the problem names the missing container: ${String(health["problem"])}`);
    });

    let launcher = launch();
    let generation = 0;
    await step("functions: the self-test blocks every attack on the server's data, secrets, memory and ports", async () => {
      const health = await ready("the first self-test");
      const canary = obj(health["canary"], "canary");
      generation = num(canary["generation"], "generation");
      const probes = arr(canary["probes"], "probes").map((probe) => obj(probe, "probe"));
      ok(probes.length >= 20, `the self-test ran ${probes.length} attacks`);
      const open = probes.filter((probe) => probe["blocked"] !== true).map((probe) => str(probe["probe"], "probe"));
      equal(open, [], "no attack got through");
      const names = probes.map((probe) => str(probe["probe"], "probe"));
      for (const target of [`read ${path.resolve(dataDir)}`, `read ${secretFile}`, `connect to tcp:127.0.0.1:${port}`, `connect to tcp:127.0.0.1:${internalPort}`]) {
        ok(names.includes(target), `the self-test attacked "${target}"`);
      }
      ok(names.some((name) => name.startsWith("open the memory of process")), "the self-test attacked another process's memory");
      ok(names.some((name) => name.startsWith("connect to unix:")), "the self-test attacked the server socket");
      for (const target of ["create a file in /tmp", "open the runner for writing", "stop the canary runner", "continue the canary runner", "kill and reap the canary runner"]) {
        ok(names.includes(target), `the self-test checked "${target}"`);
      }
    });

    await step("functions: until the server sends limits, the container caps all runners at its CPU ceiling and each runner at a quarter of it", async () => {
      const health = await until("the first status with CPU limits", 30_000, async () => {
        const current = await functions();
        return num(current["totalCpuMilli"], "totalCpuMilli") > 0 ? current : undefined;
      });
      const total = num(health["totalCpuMilli"], "totalCpuMilli");
      equal(num(health["cpuCeilingMilli"], "cpuCeilingMilli"), total, "the container reports its CPU ceiling");
      equal(num(health["perRunnerCpuMilli"], "perRunnerCpuMilli"), Math.max(1, Math.floor(total / 4)), `each runner gets a quarter of ${total} millicores`);
      equal(arr(health["shares"], "shares").filter((share) => obj(share, "share")["frozen"] === true), [], "no runner is frozen");
    });

    await step("functions: a killed functions container makes functions unavailable while the database keeps working, and functions recover", async () => {
      await launcher.kill();
      const down = await until("the server to notice the container is gone", 30_000, async () => {
        const health = await functions();
        return health["connected"] === false ? health : undefined;
      });
      equal(down["ready"], false, "functions are not ready without the container");
      await databaseWorks("the functions container is down");
      launcher = launch();
      const back = await ready("the self-test after the restart", generation);
      generation = num(obj(back["canary"], "canary")["generation"], "generation");
      await databaseWorks("functions are back");
      await launcher.kill();
    });

    await step("functions: a launcher of another build is refused with a clear reason", async () => {
      const other = path.join(root, "other-build");
      const binDir = path.join(other, "fn");
      fs.cpSync(path.dirname(runner), binDir, { recursive: true });
      fs.writeFileSync(path.join(other, "build-id"), "0123456789abcdef\n");
      launch(path.join(binDir, path.basename(runner)));
      const refused = await until("the server to refuse the other build", 60_000, async () => {
        const health = await functions();
        return /build 0123456789abcdef/.test(String(health["problem"])) ? health : undefined;
      });
      equal([refused["connected"], refused["ready"]], [false, false], "the other build is never connected");
      await databaseWorks("a launcher of another build is refused");
    });

    await step("functions: gVisor isolation refuses to start outside gVisor without per-runner uids", async () => {
      for (const launcherOfOtherBuild of launchers) await launcherOfOtherBuild.kill();
      const refused = launch(runner, ["--isolation", "gvisor", "--socket", path.join(socketDir, "gvisor.sock"), "--runner-uids", "200000-200063", "--container-memory-mib", "1024"]);
      equal(await refused.exitCode(30_000), 2, "the launcher exits with code 2");
      ok(refused.output.some((line) => line.startsWith("launcher refused: gvisor isolation needs")), `the launcher says why: ${refused.output.join(" | ")}`);
      const unsafe = launch(runner, ["--isolation", "runc", "--socket", path.join(socketDir, "test.sock"), "--round-trip-engine"]);
      equal(await unsafe.exitCode(30_000), 2, "the test engine never starts outside a test container");
    });
  } finally {
    for (const launcher of launchers) await launcher.kill();
    await node.stop();
    fs.rmSync(root, { recursive: true, force: true });
  }
}
