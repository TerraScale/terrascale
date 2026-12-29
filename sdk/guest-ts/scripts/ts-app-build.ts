import { existsSync, mkdirSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { delimiter, dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { detectHostFunctions, extractExports, renderPluginDts } from "./dts.ts";
import { formatCodeFrame, rewriteStackWithSourceMap } from "./errors.ts";
import { resolveToolchain } from "./toolchain.ts";

const SDK_ENTRY_PATH = resolve(dirname(fileURLToPath(import.meta.url)), "..", "src", "index.ts");

interface BuildArgs {
  readonly entry: string;
  readonly out: string;
  readonly dts: string;
  readonly jsOut: string;
  readonly hosts: readonly string[] | undefined;
  readonly exposes: readonly string[] | undefined;
  readonly allHosts: boolean;
  readonly skipOpt: boolean;
  readonly skipTypecheck: boolean;
  readonly minify: boolean;
  readonly explainError: string | undefined;
  readonly mapPath: string | undefined;
}

const CORE_WASM_HEADER = new Uint8Array([0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00]);
const ALL_HOSTS = [
  "ts_db",
  "ts_files",
  "ts_queues",
  "ts_jobs",
  "ts_auth",
  "ts_secrets",
  "ts_http_fetch",
  "ts_crypto",
  "ts_realtime",
  "ts_log",
  "ts_app_call",
  "ts_telemetry",
] as const;

function parseArgs(argv: readonly string[]): BuildArgs {
  let entry = "src/index.ts";
  let out = "dist/app.wasm";
  let dts: string | undefined;
  let jsOut: string | undefined;
  let hosts: string[] | undefined;
  let exposes: string[] | undefined;
  let allHosts = false;
  let skipOpt = false;
  let skipTypecheck = false;
  let minify = false;
  let explainError: string | undefined;
  let mapPath: string | undefined;

  for (let i = 0; i < argv.length; i++) {
    const arg = argv[i]!;
    const next = () => {
      const value = argv[++i];
      if (value === undefined) {
        throw new Error(`Missing value for option ${arg}`);
      }
      return value;
    };
    switch (arg) {
      case "--entry":
      case "-e":
        entry = next();
        break;
      case "--out":
      case "-o":
        out = next();
        break;
      case "--dts":
        dts = next();
        break;
      case "--js-out":
        jsOut = next();
        break;
      case "--hosts":
        hosts = next().split(",").map((s) => s.trim()).filter(Boolean);
        break;
      case "--exposes":
        exposes = next().split(",").map((s) => s.trim()).filter(Boolean);
        break;
      case "--all-hosts":
        allHosts = true;
        break;
      case "--skip-opt":
        skipOpt = true;
        break;
      case "--skip-typecheck":
        skipTypecheck = true;
        break;
      case "--minify":
        minify = true;
        break;
      case "--explain-error":
        explainError = next();
        break;
      case "--map":
        mapPath = next();
        break;
      case "--help":
      case "-h":
        process.stdout.write(
          "Usage: ts-app-build [--entry src/index.ts] [--out dist/app.wasm] [--dts dist/plugin.d.ts]\n" +
            "  [--hosts ts_db,ts_realtime] [--all-hosts] [--minify] [--skip-opt] [--skip-typecheck]\n" +
            "  [--explain-error <text> --map dist/index.js.map]\n",
        );
        process.exit(0);
        break;
      default:
        throw new Error(`Unknown argument: ${arg}`);
    }
  }

  const outAbs = resolve(out);
  const outDir = dirname(outAbs);
  return {
    entry: resolve(entry),
    out: outAbs,
    dts: resolve(dts ?? join(outDir, "plugin.d.ts")),
    jsOut: resolve(jsOut ?? join(outDir, "index.js")),
    hosts,
    exposes,
    allHosts,
    skipOpt,
    skipTypecheck,
    minify,
    explainError,
    mapPath: mapPath ? resolve(mapPath) : undefined,
  };
}

function hasCoreWasmHeader(bytes: Uint8Array): boolean {
  if (bytes.length < CORE_WASM_HEADER.length) {
    return false;
  }
  for (let i = 0; i < CORE_WASM_HEADER.length; i++) {
    if (bytes[i] !== CORE_WASM_HEADER[i]) {
      return false;
    }
  }
  return true;
}

function findTsconfig(entryPath: string): string | null {
  let dir = dirname(entryPath);
  for (let i = 0; i < 6; i++) {
    const candidate = join(dir, "tsconfig.json");
    if (existsSync(candidate)) {
      return candidate;
    }
    const parent = dirname(dir);
    if (parent === dir) break;
    dir = parent;
  }
  return null;
}

function formatTscOutput(output: string): string {
  const diagRe = /^([^(]+)\((\d+),(\d+)\):\s*error\s+(TS\d+):\s*(.+)$/;
  const out: string[] = [];
  for (const line of output.split(/\r?\n/)) {
    const m = diagRe.exec(line);
    if (m) {
      out.push(formatCodeFrame(resolve(m[1]!), Number(m[2]), Number(m[3]), `${m[4]}: ${m[5]}`));
    } else if (line.trim().length > 0) {
      out.push(line);
    }
  }
  return out.join("\n");
}

function runTypecheck(entryPath: string): void {
  const tsconfig = findTsconfig(entryPath);
  if (!tsconfig) {
    return;
  }
  const tscBin = Bun.which("tsc");
  if (!tscBin) {
    return;
  }
  const proc = Bun.spawnSync([tscBin, "--noEmit", "-p", tsconfig], {
    stdout: "pipe",
    stderr: "pipe",
  });
  if (proc.exitCode !== 0) {
    const text = `${proc.stdout.toString()}\n${proc.stderr.toString()}`.trim();
    throw new Error(`TypeScript check failed:\n${formatTscOutput(text)}`);
  }
}

async function main(): Promise<void> {
  const startedAt = performance.now();
  const args = parseArgs(process.argv.slice(2));

  if (args.explainError !== undefined) {
    const mapFile = args.mapPath ?? `${args.jsOut}.map`;
    process.stdout.write(`${rewriteStackWithSourceMap(args.explainError, mapFile)}\n`);
    return;
  }

  if (!existsSync(args.entry)) {
    throw new Error(`Entry file not found: ${args.entry}`);
  }

  if (!args.skipTypecheck) {
    runTypecheck(args.entry);
  }

  const outDir = dirname(args.out);
  mkdirSync(outDir, { recursive: true });
  mkdirSync(dirname(args.jsOut), { recursive: true });
  mkdirSync(dirname(args.dts), { recursive: true });

  const entrySource = readFileSync(args.entry, "utf8");
  const exports = extractExports(entrySource, args.entry, args.exposes);
  const hostFunctions = args.allHosts
    ? [...ALL_HOSTS]
    : detectHostFunctions(args.entry, args.hosts);

  const dtsText = renderPluginDts({ exports, hostFunctions });
  writeFileSync(args.dts, dtsText, "utf8");

  const hasManualQuote = /^\s*export\s+(?:async\s+)?function\s+payment_quote\s*\(/m.test(entrySource);
  const hasManualConfirm = /^\s*export\s+(?:async\s+)?function\s+payment_confirm\s*\(/m.test(entrySource);
  const needsPaymentShim =
    exports.includes("payment_quote") &&
    exports.includes("payment_confirm") &&
    (!hasManualQuote || !hasManualConfirm);

  let bundleEntry = args.entry;
  let shimPath: string | undefined;
  if (needsPaymentShim) {
    shimPath = join(dirname(args.jsOut), ".ts-app-entry.ts");
    const lines = [`export * from ${JSON.stringify(args.entry)};`];
    if (!hasManualQuote) {
      lines.push(`export { payment_quote } from ${JSON.stringify(SDK_ENTRY_PATH)};`);
    }
    if (!hasManualConfirm) {
      lines.push(`export { payment_confirm } from ${JSON.stringify(SDK_ENTRY_PATH)};`);
    }
    writeFileSync(shimPath, `${lines.join("\n")}\n`, "utf8");
    bundleEntry = shimPath;
  }

  const bundleStart = performance.now();
  let buildResult: Awaited<ReturnType<typeof Bun.build>>;
  try {
    buildResult = await Bun.build({
      entrypoints: [bundleEntry],
      target: "browser",
      format: "cjs",
      minify: args.minify,
      sourcemap: "external",
      outdir: dirname(args.jsOut),
      naming: args.jsOut.slice(dirname(args.jsOut).length + 1),
    });
  } finally {
    if (shimPath) {
      rmSync(shimPath, { force: true });
    }
  }
  const bundleMs = performance.now() - bundleStart;

  if (!buildResult.success) {
    const formatted = buildResult.logs.map((log) => {
      if (log.position) {
        return formatCodeFrame(
          log.position.file,
          log.position.line,
          log.position.column,
          log.message,
        );
      }
      return log.message;
    });
    throw new Error(`Bun bundle failed:\n${formatted.join("\n")}`);
  }

  const mapFile = `${args.jsOut}.map`;
  const toolchain = await resolveToolchain();
  const extismArgs = [args.jsOut, "-i", args.dts, "-o", args.out];
  if (args.skipOpt) {
    extismArgs.push("--skip-opt");
  }

  const compileStart = performance.now();
  const env = {
    ...process.env,
    PATH: `${toolchain.binaryenBin}${delimiter}${process.env.PATH ?? ""}`,
  };
  const proc = Bun.spawnSync([toolchain.extismJs, ...extismArgs], {
    env,
    stdout: "pipe",
    stderr: "pipe",
  });
  const compileMs = performance.now() - compileStart;

  if (proc.exitCode !== 0) {
    const rawErr = `${proc.stderr.toString()}\n${proc.stdout.toString()}`.trim();
    throw new Error(
      `extism-js failed (exit ${proc.exitCode}):\n${rewriteStackWithSourceMap(rawErr, mapFile)}`,
    );
  }

  const wasmBytes = new Uint8Array(readFileSync(args.out));
  if (!hasCoreWasmHeader(wasmBytes)) {
    throw new Error(`Output ${args.out} is not a valid core WebAssembly module.`);
  }

  const totalMs = performance.now() - startedAt;
  process.stdout.write(
    `${JSON.stringify({
      ok: true,
      out: args.out,
      dts: args.dts,
      js: args.jsOut,
      map: mapFile,
      exports,
      hostFunctions,
      wasmBytes: wasmBytes.length,
      bundleMs: Math.round(bundleMs * 10) / 10,
      compileMs: Math.round(compileMs * 10) / 10,
      totalMs: Math.round(totalMs * 10) / 10,
    })}\n`,
  );
}

main().catch((error: unknown) => {
  const message = error instanceof Error ? error.message : String(error);
  process.stderr.write(`${message}\n`);
  process.exit(1);
});
