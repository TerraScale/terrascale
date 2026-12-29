import { createHash } from "node:crypto";
import { chmodSync, existsSync, mkdirSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { homedir } from "node:os";
import { delimiter, join } from "node:path";
import { gunzipSync } from "node:zlib";

export const EXTISM_JS_VERSION = "v1.7.0";
export const BINARYEN_VERSION = "version_120";

const EXTISM_JS_ASSETS: Record<string, { readonly file: string; readonly sha256: string; readonly exe: string }> = {
  "linux-x64": {
    file: "extism-js-x86_64-linux-v1.7.0.gz",
    sha256: "63b72da2f5e88655522dc21477de549f238a2f40546a69ce4e0fce7e78654035",
    exe: "extism-js",
  },
  "linux-arm64": {
    file: "extism-js-aarch64-linux-v1.7.0.gz",
    sha256: "025f4050b199d68413c159bde1187271ae270021a9f7171e7beb509922821f2a",
    exe: "extism-js",
  },
  "darwin-arm64": {
    file: "extism-js-aarch64-macos-v1.7.0.gz",
    sha256: "12c01c2bb2240a6a05a4f8babe680c793c397d84e6a1497a7ca1312e78a475c3",
    exe: "extism-js",
  },
  "darwin-x64": {
    file: "extism-js-x86_64-macos-v1.7.0.gz",
    sha256: "cce4a756eceb34b5aaac5ea864607d6c8b0610535e2c1b0c05a96bdbda69c7bb",
    exe: "extism-js",
  },
  "win32-x64": {
    file: "extism-js-x86_64-windows-v1.7.0.gz",
    sha256: "409ac023f88f79d763fbf9dd5bb5d9b2fd595ac452e0822d49bf7d05bf6794be",
    exe: "extism-js.exe",
  },
  "win32-arm64": {
    file: "extism-js-aarch64-windows-v1.7.0.gz",
    sha256: "60ce28cb20d63aa27a4bec555e692891c0353b5db52684383a9891030e19006d",
    exe: "extism-js.exe",
  },
};

const BINARYEN_ASSETS: Record<string, { readonly file: string; readonly sha256: string; readonly dir: string }> = {
  "linux-x64": {
    file: "binaryen-version_120-x86_64-linux.tar.gz",
    sha256: "ddb097af51d1bdb17300d986b0de7d97422f1933dedb4c9eda3510e0bf4076cc",
    dir: "binaryen-version_120",
  },
  "darwin-x64": {
    file: "binaryen-version_120-x86_64-macos.tar.gz",
    sha256: "fa7e6be27c0885f7595220bc8eae08cedd5d6c54b1097eec0e71264b48167df3",
    dir: "binaryen-version_120",
  },
  "darwin-arm64": {
    file: "binaryen-version_120-arm64-macos.tar.gz",
    sha256: "65f4163853897ff86897c067010aba37507a5ba34e1c2cba25593f0a67909510",
    dir: "binaryen-version_120",
  },
  "win32-x64": {
    file: "binaryen-version_120-x86_64-windows.tar.gz",
    sha256: "c471e2847242f40b57553a7f8742d5527034b0a14d67af27a43544ace1c180a8",
    dir: "binaryen-version_120",
  },
};

export interface ToolchainPaths {
  readonly extismJs: string;
  readonly binaryenBin: string;
}

function cacheRoot(): string {
  const override = process.env.TS_TOOLCHAIN_CACHE;
  if (override) {
    return override;
  }
  const xdg = process.env.XDG_CACHE_HOME;
  if (xdg) {
    return join(xdg, "terrascale", "guest-ts");
  }
  return join(homedir(), ".cache", "terrascale", "guest-ts");
}

function findOnPath(executable: string): string | null {
  const pathEnv = process.env.PATH ?? "";
  for (const dir of pathEnv.split(delimiter)) {
    if (!dir) continue;
    const candidate = join(dir, executable);
    if (existsSync(candidate)) {
      return candidate;
    }
  }
  return null;
}

function sha256Hex(bytes: Uint8Array): string {
  return createHash("sha256").update(bytes).digest("hex");
}

async function downloadVerified(url: string, expectedSha256: string): Promise<Uint8Array> {
  const response = await fetch(url);
  if (!response.ok) {
    throw new Error(`Failed to download ${url}: HTTP ${response.status}`);
  }
  const bytes = new Uint8Array(await response.arrayBuffer());
  const actual = sha256Hex(bytes);
  if (actual !== expectedSha256) {
    throw new Error(`Checksum mismatch for ${url}: expected ${expectedSha256}, got ${actual}`);
  }
  return bytes;
}

export async function ensureExtismJs(): Promise<string> {
  const envPath = process.env.TS_EXTISM_JS;
  if (envPath && existsSync(envPath)) {
    return envPath;
  }
  const key = `${process.platform}-${process.arch}`;
  const asset = EXTISM_JS_ASSETS[key];
  const exeName = asset?.exe ?? (process.platform === "win32" ? "extism-js.exe" : "extism-js");
  const onPath = findOnPath(exeName);
  if (onPath) {
    return onPath;
  }
  const dir = join(cacheRoot(), `extism-js-${EXTISM_JS_VERSION}`);
  const target = join(dir, exeName);
  if (existsSync(target)) {
    return target;
  }
  if (!asset) {
    throw new Error(`No pinned extism-js ${EXTISM_JS_VERSION} binary for ${key}. Set TS_EXTISM_JS.`);
  }
  mkdirSync(dir, { recursive: true });
  const url = `https://github.com/extism/js-pdk/releases/download/${EXTISM_JS_VERSION}/${asset.file}`;
  process.stderr.write(`Downloading extism-js ${EXTISM_JS_VERSION} (${key})...\n`);
  const compressed = await downloadVerified(url, asset.sha256);
  const binary = gunzipSync(compressed);
  writeFileSync(target, binary);
  if (process.platform !== "win32") {
    chmodSync(target, 0o755);
  }
  return target;
}

export async function ensureBinaryen(): Promise<string> {
  const mergeName = process.platform === "win32" ? "wasm-merge.exe" : "wasm-merge";
  const optName = process.platform === "win32" ? "wasm-opt.exe" : "wasm-opt";

  const envDir = process.env.TS_BINARYEN_BIN;
  if (envDir && existsSync(join(envDir, mergeName)) && existsSync(join(envDir, optName))) {
    return envDir;
  }
  const mergePath = findOnPath(mergeName);
  const optPath = findOnPath(optName);
  if (mergePath && optPath) {
    return join(mergePath, "..");
  }
  const key = `${process.platform}-${process.arch}`;
  const asset = BINARYEN_ASSETS[key];
  const dir = join(cacheRoot(), `binaryen-${BINARYEN_VERSION}`);
  const binDir = join(dir, asset?.dir ?? `binaryen-${BINARYEN_VERSION}`, "bin");
  if (existsSync(join(binDir, mergeName)) && existsSync(join(binDir, optName))) {
    return binDir;
  }
  if (!asset) {
    throw new Error(
      `No pinned binaryen ${BINARYEN_VERSION} archive for ${key}. Install binaryen or set TS_BINARYEN_BIN.`,
    );
  }
  mkdirSync(dir, { recursive: true });
  const url = `https://github.com/WebAssembly/binaryen/releases/download/${BINARYEN_VERSION}/${asset.file}`;
  const archivePath = join(dir, asset.file);
  process.stderr.write(`Downloading binaryen ${BINARYEN_VERSION} (${key})...\n`);
  const bytes = await downloadVerified(url, asset.sha256);
  writeFileSync(archivePath, bytes);
  const proc = Bun.spawnSync(["tar", "-xzf", archivePath, "-C", dir], {
    stdout: "pipe",
    stderr: "pipe",
  });
  rmSync(archivePath, { force: true });
  if (proc.exitCode !== 0) {
    throw new Error(`Failed to extract binaryen archive: ${proc.stderr.toString()}`);
  }
  if (!existsSync(join(binDir, mergeName))) {
    throw new Error(`Extracted binaryen archive did not contain ${join(binDir, mergeName)}`);
  }
  return binDir;
}

export async function resolveToolchain(): Promise<ToolchainPaths> {
  const [extismJs, binaryenBin] = await Promise.all([ensureExtismJs(), ensureBinaryen()]);
  return { extismJs, binaryenBin };
}

export function verifyCachedFile(path: string, expectedSha256: string): boolean {
  if (!existsSync(path)) {
    return false;
  }
  return sha256Hex(readFileSync(path)) === expectedSha256;
}
