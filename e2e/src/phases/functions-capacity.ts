import { randomBytes } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { arr, equal, num, obj, ok, str, type JsonObject } from "../assert.ts";
import { ClusterNode } from "../cluster.ts";
import type { Context } from "../context.ts";
import { expectJson, HttpClient, type HttpResponse } from "../http.ts";
import type { Step } from "../runner.ts";
import { reservePorts, resolveDotnetRoot, resolveServerBinary } from "../server.ts";
import { createTenant } from "../tenant.ts";

const repoRoot = path.resolve(import.meta.dirname, "..", "..", "..");
const runnerDir = path.join(repoRoot, "src", "TerraScale.Functions.Runner", "bin", "Release", "net11.0");
const windowSeconds = 2;
const testSlots = 4;
const inEffect = [[0, testSlots, 300], [1, testSlots / 2, 150], [2, 0, 150]] as const;
const testLimits = {
  TS_FUNCTIONS_CAPACITY_SLOTS: String(testSlots), TS_FUNCTIONS_GUARD_P95_RATIO: "2", TS_FUNCTIONS_GUARD_P99_RATIO: "2",
  TS_FUNCTIONS_GUARD_P95_FLOOR_MS: "1000", TS_FUNCTIONS_GUARD_P99_FLOOR_MS: "1000", TS_FUNCTIONS_GUARD_PRESSURE_PERCENT: "10",
};
const restoreSeconds = 4;

type Run = { status: number; body: JsonObject; retryAfter: string | null; elapsedMs: number };

function resolveRunner(): string {
  const fromEnv = process.env["TS_FN_RUNNER_BIN"];
  const binary = fromEnv !== undefined && fromEnv.length > 0 ? path.resolve(fromEnv) : path.join(runnerDir, "ts-fn-runner");
  ok(fs.existsSync(binary), `ts-fn-runner is missing at ${binary}; run "dotnet build TerraScale.slnx -c Release" or set TS_FN_RUNNER_BIN`);
  return binary;
}

function projectId(): string {
  const alphabet = "0123456789abcdefghjkmnpqrstvwxyz";
  return Array.from(randomBytes(26), (byte) => alphabet[byte % 32]).join("");
}

function sleep(ms: number): Promise<void> {
  return new Promise((resolve) => setTimeout(resolve, ms));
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
    await sleep(200);
  }
  throw new Error(`timed out waiting for ${label}${last instanceof Error ? `: ${last.message}` : ""}`);
}

function pinnedCpu(): string {
  const configured = process.env["TS_E2E_CAPACITY_CPU"];
  return configured !== undefined && /^\d+$/.test(configured) ? configured : String(Math.max(0, os.cpus().length - 1));
}

class DatabaseLoad {
  #running = true;
  #done: Promise<void>;
  readonly errors: string[] = [];
  writes = 0;

  constructor(http: HttpClient, base: string, token: string) {
    this.#done = this.#loop(http, base, token);
  }

  async #loop(http: HttpClient, base: string, token: string): Promise<void> {
    while (this.#running) {
      const id = `load-${this.writes % 64}`;
      try {
        const written = await http.send("PUT", `${base}/collections/load/documents/${id}`, { token, json: { n: this.writes } });
        if (written.status >= 300) this.errors.push(`write ${written.status}`);
        const read = await http.get(`${base}/collections/load/documents/${id}`, { token });
        if (read.status !== 200) this.errors.push(`read ${read.status}`);
        this.writes += 1;
      } catch (error) {
        this.errors.push(error instanceof Error ? error.message : String(error));
      }
      await sleep(15);
    }
  }

  async stop(): Promise<void> {
    this.#running = false;
    await this.#done;
  }
}

export async function functionsCapacityPhase(_ctx: Context, step: Step): Promise<void> {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-capacity-e2e-"));
  const mailDir = path.join(root, "mail");
  fs.mkdirSync(mailDir);
  const pressureFile = path.join(root, "memory.pressure");
  fs.writeFileSync(pressureFile, "some avg10=0.00 avg60=0.00 avg300=0.00 total=0\nfull avg10=0.00 avg60=0.00 avg300=0.00 total=0\n");
  const [port, internalPort] = (await reservePorts(2)).ports;
  ok(port !== undefined && internalPort !== undefined, "two reserved ports");
  const peerSecret = `capacity-peer-${randomBytes(24).toString("hex")}`;
  const secretFile = path.join(root, "peer_secret");
  fs.writeFileSync(secretFile, peerSecret, { mode: 0o600 });
  const dataDir = path.join(root, "data");
  fs.mkdirSync(dataDir);
  const cpu = pinnedCpu();
  const serverWrapper = path.join(root, "pinned-server");
  fs.writeFileSync(serverWrapper, `#!/usr/bin/env bash\nexec taskset -c ${cpu} "${resolveServerBinary()}" "$@"\n`, { mode: 0o700 });
  const dotnetRoot = resolveDotnetRoot();
  const node = new ClusterNode(serverWrapper, dotnetRoot, {
    name: "capacity-1", region: "local", port, internalPort, dataDir,
    env: {
      TS_INTERNAL_PORT: String(internalPort), TS_INTERNAL_BIND: "127.0.0.1", TS_PEER_SECRET_FILE: secretFile,
      TS_FUNCTIONS: "1", TS_FUNCTIONS_RUNNER: resolveRunner(), TS_FUNCTIONS_TEST_ENGINE: "1", TS_FUNCTIONS_WARM_START: "1",
      TS_FUNCTIONS_CAPACITY_TEST: "1", TS_FUNCTIONS_GUARD_WINDOW_SECONDS: String(windowSeconds),
      TS_FUNCTIONS_GUARD_RESTORE_SECONDS: String(restoreSeconds), TS_FUNCTIONS_PRESSURE_PATH: pressureFile,
      TS_SMTP_CAPTURE_DIR: mailDir, ...testLimits,
    },
  });
  const http = new HttpClient(node.url);
  const internal = new HttpClient(str(node.internalUrl, "internal url"));
  const peer = { "x-terrascale-peer-secret": peerSecret };
  const metrics = async (): Promise<JsonObject> => expectJson(await internal.get("/internal/metrics", { headers: peer }), 200, "metrics");
  const capacity = async (): Promise<JsonObject> => obj((await metrics())["functionsCapacity"], "functionsCapacity");
  const health = async (): Promise<JsonObject> => obj((await metrics())["functions"], "functions");
  const guard = async (): Promise<JsonObject> => obj((await capacity())["guard"], "guard");
  const run = async (project: string, plan: string, handler: string, wallMs: number, lane = "Interactive"): Promise<Run> => {
    const started = Date.now();
    const timeoutMs = HttpClient.defaultTimeoutMs + (handler === "sleep" ? wallMs : 0);
    const res: HttpResponse = await internal.post("/internal/functions-capacity/test/run", { projectId: project, plan, lane, handler, wallMs }, { headers: peer, timeoutMs });
    return { status: res.status, body: obj(res.body, "run"), retryAfter: res.headers.get("retry-after"), elapsedMs: Date.now() - started };
  };
  const deliver = async (project: string, plan: string, handler: string, wallMs: number): Promise<string> =>
    str(expectJson(await internal.post("/internal/functions-capacity/test/deliveries", { projectId: project, plan, lane: "Background", handler, wallMs }, { headers: peer }), 202, "deliver")["id"], "delivery id");
  const delivery = async (id: string): Promise<JsonObject> =>
    expectJson(await internal.get(`/internal/functions-capacity/test/deliveries/${id}`, { headers: peer }), 200, "delivery");
  const slowdown = async (addedMs: number): Promise<void> => {
    equal((await internal.send("PUT", "/internal/functions-capacity/test/slowdown", { headers: peer, json: { addedMs } })).status, 204, "set the synthetic slowdown");
  };
  const level = async (wanted: 0 | 1 | 2, timeoutMs: number): Promise<JsonObject> =>
    until(`guard level ${wanted} with its slots and CPU limit`, timeoutMs, async () => {
      const report = await capacity();
      equal([report["guardLevel"], report["effectiveSlots"], report["sentTotalCpuMilli"]], inEffect[wanted], `level, slots and CPU limit, guard ${JSON.stringify(report["guard"])}`);
      return report;
    });
  const keepBusy = (): { stop(): Promise<void> } => {
    let running = true;
    const done = (async () => {
      while (running) {
        await run(projectId(), "pro", "whoami", 5_000);
        await sleep(100);
      }
    })();
    return { stop: async () => { running = false; await done; } };
  };
  let load: DatabaseLoad | undefined;
  try {
    node.start();
    await node.waitReady(120_000);
    await until("functions ready with admission", 180_000, async () => {
      const [pool, report] = [await health(), await capacity()];
      return pool["ready"] === true && report["ready"] === true ? report : undefined;
    });
    const tenant = await createTenant(http, "capacity", "main");
    const base = `/projects/${tenant.projectId}/databases/main`;
    expectJson(await http.post(`${base}/collections`, { name: "load", mode: "Schemaless" }, { token: tenant.key }), 201, "create the load collection");
    load = new DatabaseLoad(http, base, tenant.key);
    await step("functions capacity: the working limits come from the test environment, with margins so wide that only injected slowdown or pressure moves the guard", async () => {
      const working = obj(obj((await capacity())["working"], "working")["limits"], "working limits");
      equal(working["slots"], testSlots, "the test slots apply");
      equal([working["cpuMilli"], working["memoryBytes"]], [300, 512 * 1024 * 1024], "CPU and memory keep their defaults");
      const margin = obj(working["margin"], "margin");
      equal([margin["p95FloorMs"], margin["p99FloorMs"], margin["pressurePercent"]], [1000, 1000, 10], "the wide test margins apply");
      await until("the default working CPU in the functions container", 20_000, async () => ((await health())["totalCpuMilli"] === 300 ? true : undefined));
    });

    await step("functions capacity: a project at its cap waits while another project is served, then gets 429", async () => {
      await until("the test slots in admission", 10_000, async () => (num((await capacity())["effectiveSlots"], "effectiveSlots") === testSlots ? true : undefined));
      const capped = projectId();
      const other = projectId();
      for (const project of [capped, other]) {
        const warm = await run(project, "free", "whoami", 30_000);
        equal([warm.status, warm.body["status"], warm.body["outcome"]], [200, "ran", "completed"], "the project is ready to be served at once");
      }
      let held: Run | undefined;
      const holding = run(capped, "free", "sleep", 6_000).then((result) => { held = result; return result; });
      await until("the capped project's first invocation to run", 30_000, async () => {
        if (held !== undefined) throw new Error(`the first invocation ended before it was seen running: ${held.status} ${JSON.stringify(held.body)}`);
        return num((await capacity())["slotsInUse"], "slotsInUse") >= 1 ? true : undefined;
      });
      let waitingSettled = false;
      const waiting = run(capped, "free", "whoami", 5_000).finally(() => { waitingSettled = true; });
      await until("the capped project's second invocation to queue", 2_000, async () =>
        (await capacity())["waitingInteractive"] === 1 ? true : undefined);
      const served = await run(other, "free", "whoami", 5_000);
      equal([served.status, served.body["status"], served.body["outcome"]], [200, "ran", "completed"], "the other project is served");
      ok(!waitingSettled, `the capped project was still waiting when the other project was served (${served.elapsedMs} ms, queued ${served.body["waitedMs"]} ms)`);
      const answer = await waiting;
      equal([answer.status, answer.body["reason"]], [429, "project_concurrency"], "the capped project gets 429 after the wait");
      ok(answer.elapsedMs >= 1_900, `the capped project waited about 2 s (${answer.elapsedMs} ms)`);
      ok(answer.retryAfter !== null && Number(answer.retryAfter) >= 1, `429 carries Retry-After (${String(answer.retryAfter)})`);
      equal((await holding).status, 200, "the first invocation finished");
    });

    let fullProjects: Promise<Run>[] = [];
    await step("functions capacity: a full server queues a call for 2 s, then answers 503 functions_busy with Retry-After and the position", async () => {
      await level(0, 60_000);
      const ended: string[] = [];
      fullProjects = Array.from({ length: testSlots }, (_, index) => run(projectId(), "pro", "sleep", 9_000).then((result) => {
        ended.push(`call ${index + 1} after ${result.elapsedMs} ms: ${result.status} ${JSON.stringify(result.body)}`);
        return result;
      }));
      await until("every slot in use", 30_000, async () => (num((await capacity())["slotsInUse"], "slotsInUse") === testSlots ? true : undefined));
      const before = num((await capacity())["busyServerFull"], "busyServerFull");
      const answer = await run(projectId(), "pro", "whoami", 5_000);
      equal([answer.status, answer.body["status"], answer.body["reason"]], [503, "busy", "server_full"],
        `a full server answers functions_busy; this call after ${answer.elapsedMs} ms: ${JSON.stringify(answer.body)}; long calls that ended before: ${ended.length === 0 ? "none" : ended.join(", ")}`);
      ok(answer.elapsedMs >= 1_900 && answer.elapsedMs < 5_000, `it waited about 2 s in the fair queue (${answer.elapsedMs} ms)`);
      equal(answer.body["queuePosition"], 1, "the answer carries the queue position");
      ok(answer.retryAfter !== null && Number(answer.retryAfter) >= 1, `503 carries Retry-After (${String(answer.retryAfter)})`);
      const report = await capacity();
      equal(num(report["busyServerFull"], "busyServerFull"), before + 1, "functions_busy is counted");
      ok(num(report["functionsBusy"], "functionsBusy") >= 1, "the busy total is in the metrics");
    });

    await step("functions capacity: background work is deferred while the server is full and runs later without using an attempt", async () => {
      const id = await deliver(projectId(), "hobby", "whoami", 5_000);
      const deferred = await until("the delivery to be deferred", 10_000, async () => {
        const state = await delivery(id);
        return num(state["deferrals"], "deferrals") >= 1 ? state : undefined;
      });
      ok(arr(deferred["deferredFor"], "deferredFor").includes("server_full"), `deferred because the server is full: ${JSON.stringify(deferred["deferredFor"])}`);
      equal(deferred["attempt"], 1, "a deferral does not use an attempt");
      for (const holding of fullProjects) equal((await holding).status, 200, "the calls holding the slots finished");
      const ran = await until("the deferred delivery to run", 60_000, async () => {
        const state = await delivery(id);
        return state["state"] === "ran" ? state : undefined;
      });
      equal([ran["attempt"], ran["outcome"]], [1, "completed"], "the delivery ran once on its first attempt");
      ok(num((await capacity())["deferred"], "deferred") >= 1, "deferrals are counted");
    });

    await step("functions capacity: the latency guard halves, stops and restores functions under an injected database slowdown", async () => {
      await until("a baseline from quiet windows", 60_000, async () => {
        const baseline = (await guard())["baseline"];
        return baseline !== null && baseline !== undefined && obj(baseline, "baseline")["read"] && obj(baseline, "baseline")["write"] ? true : undefined;
      });
      await level(0, 60_000);
      await slowdown(1_500);
      await sleep(windowSeconds * 2_000);
      equal((await capacity())["guardLevel"], 0, "a slow database without functions does not stop functions");
      await slowdown(0);
      await sleep(windowSeconds * 11_000);
      const busy = keepBusy();
      await slowdown(1_500);
      const halved = await level(1, 20_000);
      await busy.stop();
      equal([halved["effectiveSlots"], halved["sentTotalCpuMilli"]], [testSlots / 2, 150], "halved: half the slots and half the working CPU");
      await until("the container to run at half CPU", 10_000, async () => ((await health())["totalCpuMilli"] === 150 ? true : undefined));
      const backgroundId = await deliver(projectId(), "pro", "sleep", 12_000);
      await until("the background delivery to run", 20_000, async () => ((await delivery(backgroundId))["state"] === "running" ? true : undefined));
      const call = run(projectId(), "pro", "sleep", 5_000);
      await until("the call and the background work to run", 20_000, async () => (num((await capacity())["slotsInUse"], "slotsInUse") >= 2 ? true : undefined));
      await slowdown(3_000);
      await level(2, 20_000);
      const refused = await run(projectId(), "pro", "whoami", 5_000);
      equal((await guard())["stopCause"], "database_latency", "latency explains the pause");
      equal([refused.status, refused.body["reason"]], [503, "guard_stopped"], "a stopped guard admits nothing new");
      ok(refused.elapsedMs < 1_500, `the stopped answer is immediate (${refused.elapsedMs} ms)`);
      await until("the background runner to be frozen", 10_000, async () =>
        arr((await health())["shares"], "shares").some((share) => obj(share, "share")["frozen"] === true) ? true : undefined);
      const finished = await call;
      equal([finished.status, finished.body["status"]], [200, "ran"], "a call that was already running finished while functions were stopped");
      await slowdown(0);
      await level(1, 60_000);
      await level(0, 60_000);
      const ran = await until("the frozen delivery to finish after the restore", 60_000, async () => {
        const state = await delivery(backgroundId);
        return state["state"] === "ran" ? state : undefined;
      });
      equal(ran["attempt"], 1, "the frozen delivery used no extra attempt");
      const steps = arr((await guard())["events"], "events").map((event) => `${String(obj(event, "event")["from"])}>${String(obj(event, "event")["to"])}`);
      for (const expected of ["0>1", "1>2", "2>1", "1>0"]) ok(steps.includes(expected), `the guard recorded ${expected}: ${steps.join(", ")}`);
    });

    await step("functions capacity: a long slowdown while functions are stopped does not move the baseline, so functions stay stopped until the database recovers", async () => {
      await level(0, 60_000);
      const busy = keepBusy();
      await until("functions to run", 10_000, async () => (num((await capacity())["admitted"], "admitted") > 0 ? true : undefined));
      await sleep(windowSeconds * 1_000);
      const before = JSON.stringify(obj((await guard())["baseline"], "baseline")["read"]);
      await slowdown(3_000);
      await level(2, 20_000);
      await busy.stop();
      const held = Date.now() + Math.max(30_000, (windowSeconds * 12 + restoreSeconds * 2) * 1_000);
      while (Date.now() < held) {
        const report = await capacity();
        equal(report["guardLevel"], 2, `functions stay stopped while the database is slow: ${JSON.stringify(report["guard"])}`);
        await sleep(1_000);
      }
      equal(JSON.stringify(obj((await guard())["baseline"], "baseline")["read"]), before, "the baseline learned nothing while functions were stopped");
      await slowdown(0);
      await level(0, 60_000);
    });

    await step("functions capacity: memory pressure of the server container stops functions and they restore when it clears", async () => {
      await level(0, 60_000);
      fs.writeFileSync(pressureFile, "some avg10=14.50 avg60=3.00 avg300=1.00 total=100\nfull avg10=12.00 avg60=2.00 avg300=1.00 total=50\n");
      await level(2, 10_000);
      equal((await run(projectId(), "pro", "whoami", 5_000)).body["reason"], "guard_stopped", "memory pressure stops new invocations");
      equal((await guard())["stopCause"], "memory_pressure", "memory pressure explains the pause");
      ok(Number((await capacity())["stopRefused"]) >= 1, "the pause reports refused attempts");
      fs.writeFileSync(pressureFile, "some avg10=0.10 avg60=3.00 avg300=1.00 total=100\nfull avg10=0.00 avg60=0.00 avg300=0.00 total=10\n");
      await level(0, 30_000);
      ok(!(await guard())["stopCause"], "the pause clears after recovery");
    });

    await step("functions capacity: a production-mode server routes the test routes like a missing path and ignores the test values, even with the test variable set", async () => {
      const [prodPort, prodInternal] = (await reservePorts(2)).ports;
      ok(prodPort !== undefined && prodInternal !== undefined, "two more reserved ports");
      const prodData = path.join(root, "production-data");
      fs.mkdirSync(prodData);
      const production = new ClusterNode(resolveServerBinary(), dotnetRoot, {
        name: "capacity-production", region: "local", port: prodPort, internalPort: prodInternal, dataDir: prodData,
        env: {
          TS_LOCAL_DEV: "false", TS_PUBLIC_URL: "https://capacity-production.test", TS_MASTER_KEY: randomBytes(32).toString("base64"),
          TS_INTERNAL_PORT: String(prodInternal), TS_INTERNAL_BIND: "127.0.0.1", TS_PEER_SECRET_FILE: secretFile,
          TS_FUNCTIONS: "1", TS_FUNCTIONS_RUNNER: resolveRunner(), TS_FUNCTIONS_CAPACITY_TEST: "1", ...testLimits,
        },
      });
      try {
        production.start();
        await production.waitReady(120_000);
        const prodClient = new HttpClient(str(production.internalUrl, "production internal url"));
        const answer = async (method: string, route: string): Promise<string> => {
          const response = await prodClient.send(method, route, method === "GET" ? { headers: peer } : { headers: peer, json: {} });
          return JSON.stringify([response.status, response.headers.get("content-type"), response.text.replace(/"requestId":"[^"]*"/, "")]);
        };
        for (const [method, route] of [["POST", "/test/run"], ["POST", "/test/deliveries"], ["GET", "/test/deliveries/d1"], ["PUT", "/test/slowdown"]] as const) {
          equal(await answer(method, `/internal/functions-capacity${route}`), await answer(method, `/internal/functions-capacity${route}-missing`), `${method} ${route} answers like a missing path`);
        }
        const report = obj(expectJson(await prodClient.get("/internal/metrics", { headers: peer }), 200, "production metrics")["functionsCapacity"], "functionsCapacity");
        equal(obj(obj(report["working"], "working")["limits"], "limits")["slots"], 8, "the production server keeps the default slots");
      } finally {
        await production.stop();
      }
    });

    await step("functions capacity: the database kept serving during the whole phase", async () => {
      const current = load;
      ok(current !== undefined, "the load ran");
      await current.stop();
      load = undefined;
      ok(current.writes > 100, `the load wrote and read ${current.writes} times`);
      equal(current.errors.filter((error) => !error.startsWith("write 429") && !error.startsWith("read 429")), [], "no database request failed");
    });
  } finally {
    await load?.stop();
    await node.stop();
    fs.rmSync(root, { recursive: true, force: true });
  }
}
