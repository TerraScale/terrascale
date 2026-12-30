import { execFile } from "node:child_process";
import { createHash } from "node:crypto";
import fs from "node:fs";
import fsp from "node:fs/promises";
import os from "node:os";
import path from "node:path";
import { promisify } from "node:util";
import { ok } from "../assert.ts";
import { compileGuestTs, guestTsDigest, sha256Hex } from "../wasm-fixtures.ts";

const execFileAsync = promisify(execFile);

export type VerticalAppId = "shell" | "retail" | "garage";

export type VerticalFixture = {
  readonly id: VerticalAppId;
  readonly bytes: Buffer;
  readonly sha256: string;
  readonly durationMs: number;
  readonly cached: boolean;
};

export type VerticalFixtures = Record<VerticalAppId, VerticalFixture>;

const fixturesRoot = path.resolve(import.meta.dirname, "../../fixtures/wasm/verticals");
const coreWasmHeader = Buffer.from([0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00]);

const cacheRoot = (): string =>
  path.join(
    process.env["TS_BUILD_CACHE"] && process.env["TS_BUILD_CACHE"] !== "off"
      ? process.env["TS_BUILD_CACHE"]
      : path.join(process.env["XDG_CACHE_HOME"] || path.join(os.homedir(), ".cache"), "terrascale", "build"),
    "wasm-verticals",
  );

function collectFiles(dir: string, out: string[] = []): string[] {
  for (const entry of fs.readdirSync(dir, { withFileTypes: true }).sort((a, b) => a.name.localeCompare(b.name))) {
    if (entry.name === "target" || entry.name === "dist" || entry.name === "node_modules") {
      continue;
    }
    const full = path.join(dir, entry.name);
    if (entry.isDirectory()) {
      collectFiles(full, out);
    } else if (entry.isFile()) {
      out.push(full);
    }
  }
  return out;
}

function fixtureDigest(id: VerticalAppId, toolTag: string): string {
  const dir = path.join(fixturesRoot, id);
  const hash = createHash("sha256");
  hash.update(`vertical=${id}\ntool=${toolTag}\n`);
  for (const file of collectFiles(dir)) {
    hash.update(path.relative(dir, file));
    hash.update("\0");
    hash.update(fs.readFileSync(file));
    hash.update("\0");
  }
  return hash.digest("hex").slice(0, 24);
}

function rustEnv(): NodeJS.ProcessEnv {
  const env: NodeJS.ProcessEnv = { ...process.env };
  const privateRustup = path.join(os.homedir(), ".cache", "tsx", "rustup");
  const privateCargo = path.join(os.homedir(), ".cache", "tsx", "cargo");
  if (!env["RUSTUP_HOME"] && fs.existsSync(privateRustup)) {
    env["RUSTUP_HOME"] = privateRustup;
  }
  if (!env["CARGO_HOME"] && fs.existsSync(privateCargo)) {
    env["CARGO_HOME"] = privateCargo;
  }
  const cargoBin = env["CARGO_HOME"] ? path.join(env["CARGO_HOME"], "bin") : undefined;
  if (cargoBin && fs.existsSync(cargoBin)) {
    env["PATH"] = `${cargoBin}:${env["PATH"] ?? ""}`;
  }
  return env;
}

async function compileRetail(outFile: string): Promise<void> {
  const cwd = path.join(fixturesRoot, "retail");
  await execFileAsync(
    "go",
    ["build", "-buildmode=c-shared", "-ldflags=-s -w", "-o", outFile, "."],
    { cwd, env: { ...process.env, GOOS: "wasip1", GOARCH: "wasm" }, timeout: 120_000 },
  );
}

async function compileGarage(outFile: string): Promise<void> {
  const cwd = path.join(fixturesRoot, "garage");
  const sharedTarget = path.join(path.dirname(cacheRoot()), "wasm-fixtures", "rust-target");
  const targetDir = fs.existsSync(sharedTarget) ? sharedTarget : path.join(cacheRoot(), "rust-target");
  const stageDir = path.join(cacheRoot(), "garage-stage");
  await fsp.mkdir(targetDir, { recursive: true });
  await fsp.mkdir(path.join(stageDir, "src"), { recursive: true });
  await fsp.copyFile(path.join(cwd, "Cargo.toml"), path.join(stageDir, "Cargo.toml"));
  await fsp.copyFile(path.join(cwd, "src", "lib.rs"), path.join(stageDir, "src", "lib.rs"));
  const sharedLock = path.resolve(fixturesRoot, "../rust/Cargo.lock");
  const ownLock = path.join(cwd, "Cargo.lock");
  if (fs.existsSync(ownLock)) {
    await fsp.copyFile(ownLock, path.join(stageDir, "Cargo.lock"));
  } else if (fs.existsSync(sharedLock)) {
    await fsp.copyFile(sharedLock, path.join(stageDir, "Cargo.lock"));
  }
  const env = { ...rustEnv(), CARGO_TARGET_DIR: targetDir };
  await execFileAsync(
    "cargo",
    ["build", "--release", "--offline", "--target", "wasm32-wasip1"],
    { cwd: stageDir, env, timeout: 180_000 },
  ).catch(async () => {
    await execFileAsync(
      "cargo",
      ["build", "--release", "--target", "wasm32-wasip1"],
      { cwd: stageDir, env, timeout: 180_000 },
    );
  });
  const built = path.join(targetDir, "wasm32-wasip1", "release", "terrascale_e2e_wasm_vertical_garage.wasm");
  await fsp.copyFile(built, outFile);
}

export async function buildVerticalFixture(id: VerticalAppId): Promise<VerticalFixture> {
  const started = Date.now();
  const cacheDisabled = process.env["TS_BUILD_CACHE"] === "off";
  const toolTag = id === "shell" ? guestTsDigest() : id === "retail" ? "go-wasip1" : "rust-wasip1";
  const digest = fixtureDigest(id, toolTag);
  const dir = cacheRoot();
  const cachedFile = path.join(dir, `${id}-${digest}.wasm`);
  if (!cacheDisabled && fs.existsSync(cachedFile)) {
    const bytes = await fsp.readFile(cachedFile);
    return { id, bytes, sha256: sha256Hex(bytes), durationMs: Date.now() - started, cached: true };
  }
  await fsp.mkdir(dir, { recursive: true });
  const tmpFile = `${cachedFile}.${process.pid}.${Date.now()}.tmp`;
  try {
    if (id === "shell") {
      await compileGuestTs(path.join(fixturesRoot, "shell"), tmpFile);
    } else if (id === "retail") {
      await compileRetail(tmpFile);
    } else {
      await compileGarage(tmpFile);
    }
    const bytes = await fsp.readFile(tmpFile);
    ok(
      bytes.length >= 8 && bytes.subarray(0, 8).equals(coreWasmHeader),
      `${id} vertical fixture did not emit a core WebAssembly module`,
    );
    await fsp.rename(tmpFile, cachedFile);
    return { id, bytes, sha256: sha256Hex(bytes), durationMs: Date.now() - started, cached: false };
  } finally {
    await fsp.rm(tmpFile, { force: true }).catch(() => undefined);
  }
}

export async function prepareVerticalFixtures(): Promise<PromiseSettledResult<VerticalFixtures>> {
  try {
    const [shell, retail, garage] = await Promise.all([
      buildVerticalFixture("shell"),
      buildVerticalFixture("retail"),
      buildVerticalFixture("garage"),
    ]);
    return { status: "fulfilled", value: { shell, retail, garage } };
  } catch (reason) {
    return { status: "rejected", reason };
  }
}
