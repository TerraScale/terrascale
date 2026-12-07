import { spawn, spawnSync } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { parseArgs } from "node:util";
import { resolveServerBinary, ServerProcess } from "../../e2e/src/server.ts";
import { generateFixtures } from "./lib/fixtures.ts";
import { renderTable, type RunnerReport, type SdkOutcome } from "./lib/report.ts";
import { createCollection, createTenant, loadSchema, type Tenant } from "./lib/setup.ts";

const ROOT = import.meta.dirname;
const REPO = path.resolve(ROOT, "..", "..");
const ALL_SDKS = ["ts-bun", "ts-node", "csharp", "go", "rust"] as const;
type SdkName = (typeof ALL_SDKS)[number];
type Mode = "all" | "e2e" | "bench";

type Options = { readonly sdks: readonly SdkName[]; readonly mode: Mode; readonly out: string; readonly only: string };

function options(): Options {
  const { values } = parseArgs({
    options: {
      sdks: { type: "string", default: "ts-bun,ts-node,csharp,go,rust" },
      mode: { type: "string", default: "all" },
      out: { type: "string", default: "results.json" },
      only: { type: "string", default: "" },
    },
    strict: true,
  });
  const sdks = (values.sdks ?? "").split(",").map((s) => s.trim()).filter((s) => s.length > 0);
  const unknown = sdks.filter((s) => !(ALL_SDKS as readonly string[]).includes(s));
  if (unknown.length > 0) {
    throw new Error(`--sdks accepts ${ALL_SDKS.join(",")} (unknown: ${unknown.join(",")})`);
  }
  const mode = values.mode ?? "all";
  if (mode !== "all" && mode !== "e2e" && mode !== "bench") {
    throw new Error(`--mode accepts all|e2e|bench (got ${mode})`);
  }
  return { sdks: sdks as SdkName[], mode, out: path.resolve(process.cwd(), values.out ?? "results.json"), only: values.only ?? "" };
}

function dotnetEnv(): NodeJS.ProcessEnv {
  const env: NodeJS.ProcessEnv = { ...process.env, DOTNET_NOLOGO: "1", DOTNET_CLI_TELEMETRY_OPTOUT: "1" };
  const version = spawnSync("dotnet", ["--version"], { encoding: "utf8", env });
  const major = Number((version.stdout ?? "").trim().split(".")[0]);
  const fallback = path.join(os.homedir(), ".local", "share", "mise", "dotnet-root");
  if ((!(major >= 11) || version.status !== 0) && fs.existsSync(fallback)) {
    env["DOTNET_ROOT"] = fallback;
    env["PATH"] = `${fallback}${path.delimiter}${env["PATH"] ?? ""}`;
  }
  return env;
}

function versionOf(command: string, args: readonly string[], env?: NodeJS.ProcessEnv): string {
  const result = spawnSync(command, args, { encoding: "utf8", env: env ?? process.env });
  return result.status === 0 ? (result.stdout ?? "").trim().split("\n")[0] ?? "" : "unavailable";
}

function step(label: string, command: string, args: readonly string[], cwd: string, env?: NodeJS.ProcessEnv): void {
  console.log(`  $ ${label}`);
  const result = spawnSync(command, args, { cwd, env: env ?? process.env, stdio: ["ignore", "inherit", "inherit"] });
  if (result.status !== 0) {
    throw new Error(`${label} failed with exit code ${result.status ?? "null"}`);
  }
}

function prepareTs(): void {
  const sdk = path.join(REPO, "sdk", "ts");
  const target = path.join(ROOT, "ts", "node_modules", "@terrascale", "sdk");
  if (!fs.existsSync(path.join(ROOT, "ts", "node_modules", "react"))) {
    step("bun install (benchmarks/sdks/ts)", "bun", ["install"], path.join(ROOT, "ts"));
  }
  fs.rmSync(target, { recursive: true, force: true });
  fs.mkdirSync(target, { recursive: true });
  step("tsc sdk/ts -> benchmarks/sdks/ts/node_modules/@terrascale/sdk", process.execPath.includes("bun") ? "bun" : "node", [
    path.join(sdk, "node_modules", "typescript", "bin", "tsc"),
    "-p",
    path.join(sdk, "tsconfig.json"),
    "--outDir",
    path.join(target, "dist"),
  ], ROOT);
  fs.copyFileSync(path.join(sdk, "package.json"), path.join(target, "package.json"));
}

function prepareCsharp(env: NodeJS.ProcessEnv): string {
  const project = path.join(ROOT, "csharp", "TerraScaleBench.csproj");
  const artifacts = path.join(ROOT, ".cache", "artifacts");
  step("dotnet build benchmarks/sdks/csharp (Release, artifacts in .cache)", "dotnet", ["build", project, "-c", "Release", "--nologo", "-v", "quiet", "--artifacts-path", artifacts], ROOT, env);
  const dll = path.join(artifacts, "bin", "TerraScaleBench", "release", "TerraScaleBench.dll");
  if (!fs.existsSync(dll)) {
    throw new Error(`build produced no ${dll}`);
  }
  return dll;
}

function prepareGo(): string {
  const binary = path.join(ROOT, ".cache", "go-bin", "terrascale-go-bench");
  step("go build benchmarks/sdks/go -> .cache/go-bin", "go", ["build", "-trimpath", "-o", binary, "."], path.join(ROOT, "go"));
  return binary;
}

function prepareRust(): string {
  const target = path.join(ROOT, ".cache", "cargo-target");
  step("cargo build --release benchmarks/sdks/rust", "cargo", ["build", "--release", "--quiet"], path.join(ROOT, "rust"), { ...process.env, CARGO_TARGET_DIR: target });
  const binary = path.join(target, "release", "terrascale-sdk-bench");
  if (!fs.existsSync(binary)) {
    throw new Error(`build produced no ${binary}`);
  }
  return binary;
}

type Invocation = { readonly command: string; readonly args: readonly string[]; readonly cwd: string; readonly env: NodeJS.ProcessEnv };

function parseResultLine(line: string, label: string): RunnerReport | null {
  try {
    return JSON.parse(line.slice(9)) as RunnerReport;
  } catch (error) {
    console.log(`  ${label} malformed @@RESULT line: ${error instanceof Error ? error.message : String(error)}`);
    return null;
  }
}

let activeChild: ReturnType<typeof spawn> | null = null;

function runRunner(label: string, inv: Invocation, timeoutMs: number): Promise<{ code: number; report: RunnerReport | null }> {
  return new Promise((resolve) => {
    console.log(`\n▶ ${label}`);
    const child = spawn(inv.command, inv.args, { cwd: inv.cwd, env: inv.env, stdio: ["ignore", "pipe", "pipe"] });
    activeChild = child;
    let report: RunnerReport | null = null;
    let buffer = "";
    const timer = setTimeout(() => {
      console.log(`  ${label} timed out after ${timeoutMs}ms, killing`);
      child.kill("SIGKILL");
    }, timeoutMs);
    child.stdout.on("data", (chunk: Buffer) => {
      buffer += chunk.toString("utf8");
      let index = buffer.indexOf("\n");
      while (index >= 0) {
        const line = buffer.slice(0, index);
        buffer = buffer.slice(index + 1);
        if (line.startsWith("@@RESULT ")) {
          report = parseResultLine(line, label);
        } else if (line.trim().length > 0) {
          console.log(`  ${line}`);
        }
        index = buffer.indexOf("\n");
      }
    });
    child.stderr.on("data", (chunk: Buffer) => process.stdout.write(chunk.toString("utf8").replace(/^/gm, "  ")));
    child.on("close", (code) => {
      clearTimeout(timer);
      if (activeChild === child) {
        activeChild = null;
      }
      if (buffer.startsWith("@@RESULT ")) {
        report = parseResultLine(buffer, label);
      }
      resolve({ code: code ?? 1, report });
    });
  });
}

function runnerEnv(base: NodeJS.ProcessEnv, tenant: Tenant, collection: string, sdk: string, fixtures: string, only: string): NodeJS.ProcessEnv {
  return {
    ...base,
    TS_URL: tenant.url,
    TS_KEY: tenant.apiKey,
    TS_USER_TOKEN: tenant.userToken,
    TS_PROJECT: tenant.projectId,
    TS_DB: tenant.database,
    TS_COLLECTION: collection,
    TS_BENCH_SDK: sdk,
    TS_BENCH_FIXTURES: fixtures,
    TS_BENCH_WORKLOAD: path.join(ROOT, "workload.json"),
    TS_BENCH_ONLY: only,
  };
}

function sdkPresence(sdk: SdkName): string | null {
  if (sdk === "go") {
    if (!fs.existsSync(path.join(REPO, "sdk", "go", "go.mod"))) {
      return "sdk/go is not present yet";
    }
    return fs.existsSync(path.join(ROOT, "go", "main.go")) ? null : "benchmarks/sdks/go/main.go missing";
  }
  if (sdk === "rust") {
    if (!fs.existsSync(path.join(REPO, "sdk", "rust", "Cargo.toml"))) {
      return "sdk/rust is not present yet";
    }
    return fs.existsSync(path.join(ROOT, "rust", "src", "main.rs")) ? null : "benchmarks/sdks/rust/src/main.rs missing";
  }
  return null;
}

async function runSdk(sdk: SdkName, opts: Options, tenant: Tenant, fixtures: string, schema: Record<string, unknown>, dotnet: NodeJS.ProcessEnv, built: Map<string, string>): Promise<SdkOutcome> {
  const missing = sdkPresence(sdk);
  if (missing !== null) {
    console.log(`\n▶ ${sdk}: skipped (${missing})`);
    return { sdk, status: "skipped", reason: missing, bench: null, e2e: null, exitCodes: {} };
  }
  const exitCodes: Record<string, number> = {};
  let bench: RunnerReport | null = null;
  let e2e: RunnerReport | null = null;
  const collection = `bench_${sdk.replace(/[^a-z0-9]/g, "_")}`;
  const env = (base: NodeJS.ProcessEnv): NodeJS.ProcessEnv => runnerEnv(base, tenant, collection, sdk, fixtures, opts.only);
  const wantE2e = opts.mode !== "bench";
  const wantBench = opts.mode !== "e2e";
  if (wantBench) {
    await createCollection(tenant, collection, schema);
  }
  if (sdk === "ts-bun" || sdk === "ts-node") {
    const runtime = sdk === "ts-bun" ? "bun" : "node";
    const tsDir = path.join(ROOT, "ts");
    if (wantE2e) {
      const args = runtime === "bun" ? ["run", "react-real-e2e.ts"] : ["react-real-e2e.ts"];
      const run = await runRunner(`${sdk}: React + TS SDK real-server E2E`, { command: runtime, args, cwd: tsDir, env: env(process.env) }, 180_000);
      exitCodes["e2e"] = run.code;
      e2e = run.report;
    }
    if (wantBench) {
      const run = await runRunner(`${sdk}: benchmarks`, { command: runtime, args: runtime === "bun" ? ["run", "bench.ts"] : ["bench.ts"], cwd: tsDir, env: env(process.env) }, 600_000);
      exitCodes["bench"] = run.code;
      bench = run.report;
    }
  } else if (sdk === "csharp") {
    const dll = built.get("csharp") ?? prepareCsharp(dotnet);
    built.set("csharp", dll);
    const csDir = path.join(ROOT, "csharp");
    if (wantE2e) {
      const run = await runRunner("csharp: .NET 11 source-gen consumer E2E", { command: "dotnet", args: [dll, "e2e"], cwd: csDir, env: env(dotnet) }, 180_000);
      exitCodes["e2e"] = run.code;
      e2e = run.report;
    }
    if (wantBench) {
      const run = await runRunner("csharp: benchmarks", { command: "dotnet", args: [dll, "bench"], cwd: csDir, env: env(dotnet) }, 600_000);
      exitCodes["bench"] = run.code;
      bench = run.report;
    }
  } else {
    const native = built.get(sdk) ?? (sdk === "go" ? prepareGo() : prepareRust());
    built.set(sdk, native);
    const cwd = path.join(ROOT, sdk);
    const title = sdk === "go" ? "go: Go SDK" : "rust: Rust SDK";
    if (wantE2e) {
      const run = await runRunner(`${title} real-server E2E`, { command: native, args: ["e2e"], cwd, env: env(process.env) }, 180_000);
      exitCodes["e2e"] = run.code;
      e2e = run.report;
    }
    if (wantBench) {
      const run = await runRunner(`${sdk}: benchmarks`, { command: native, args: ["bench"], cwd, env: env(process.env) }, 600_000);
      exitCodes["bench"] = run.code;
      bench = run.report;
    }
  }
  const failed = Object.values(exitCodes).some((code) => code !== 0) || (wantBench && bench === null);
  return { sdk, status: failed ? "failed" : "ok", bench, e2e, exitCodes };
}

async function main(): Promise<number> {
  const opts = options();
  const dotnet = dotnetEnv();
  const workload = JSON.parse(fs.readFileSync(path.join(ROOT, "workload.json"), "utf8")) as Parameters<typeof generateFixtures>[1];
  const schema = loadSchema(ROOT);
  console.log("TerraScale cross-SDK proof-of-work harness");
  console.log(`  sdks ${opts.sdks.join(",")}  mode ${opts.mode}  out ${opts.out}`);
  if (opts.sdks.some((s) => s.startsWith("ts-"))) {
    prepareTs();
  }
  const binary = resolveServerBinary();
  const server = await ServerProcess.create(binary);
  const fixtureDir = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-bench-fixtures-"));
  const stop = async (): Promise<void> => {
    activeChild?.kill("SIGKILL");
    activeChild = null;
    await server.stop();
    fs.rmSync(fixtureDir, { recursive: true, force: true });
  };
  const onSignal = (signal: NodeJS.Signals): void => {
    console.log(`\nreceived ${signal}, stopping server`);
    void stop().finally(() => process.exit(130));
  };
  process.once("SIGINT", onSignal);
  process.once("SIGTERM", onSignal);
  const startedAt = new Date().toISOString();
  const outcomes: SdkOutcome[] = [];
  try {
    const t0 = performance.now();
    const manifest = generateFixtures(fixtureDir, workload, "items");
    console.log(`  fixtures ${(manifest.sse.bytes / 1048576).toFixed(1)} MB sse, ${(manifest.live.bytes / 1048576).toFixed(1)} MB live, ${(manifest.aggregate.bytes / 1048576).toFixed(1)} MB aggregate in ${(performance.now() - t0).toFixed(0)}ms`);
    server.start();
    try {
      await server.waitUntilReady(30_000);
    } catch (error) {
      console.error(`server failed to start: ${error instanceof Error ? error.message : String(error)}\n${server.logs.dump()}`);
      return 1;
    }
    console.log(`  server ${binary}\n  url ${server.baseUrl}  data ${server.dataDir}`);
    const tenant = await createTenant(server.baseUrl, "benchdb");
    await createCollection(tenant, "items", schema);
    console.log(`  tenant project ${tenant.projectId} db ${tenant.database} collection items (schema + by_category/by_score indexes)`);
    const built = new Map<string, string>();
    for (const sdk of opts.sdks) {
      try {
        outcomes.push(await runSdk(sdk, opts, tenant, fixtureDir, schema, dotnet, built));
      } catch (error) {
        const reason = error instanceof Error ? error.message : String(error);
        console.log(`  ${sdk} failed before running: ${reason}`);
        outcomes.push({ sdk, status: "failed", reason, bench: null, e2e: null, exitCodes: {} });
      }
    }
  } finally {
    await stop();
  }
  const finishedAt = new Date().toISOString();
  const document = {
    schemaVersion: 1,
    startedAt,
    finishedAt,
    host: { platform: process.platform, arch: process.arch, cpus: os.cpus().length, cpuModel: os.cpus()[0]?.model ?? "unknown", memoryGb: Math.round(os.totalmem() / 1073741824) },
    toolchain: {
      bun: versionOf("bun", ["--version"]),
      node: versionOf("node", ["--version"]),
      dotnet: versionOf("dotnet", ["--version"], dotnet),
      go: versionOf("go", ["version"]),
      cargo: versionOf("cargo", ["--version"]),
    },
    server: { binary: path.relative(REPO, binary), mode: "local single node, fresh temp data dir" },
    workload,
    sdks: outcomes,
  };
  fs.mkdirSync(path.dirname(opts.out), { recursive: true });
  fs.writeFileSync(opts.out, `${JSON.stringify(document, null, 2)}\n`);
  console.log(`\n${renderTable(outcomes)}\n\nwrote ${opts.out}`);
  return outcomes.some((o) => o.status === "failed") ? 1 : 0;
}

process.exitCode = await main().catch((error: unknown) => {
  console.error(error instanceof Error ? (error.stack ?? error.message) : String(error));
  return 1;
});
