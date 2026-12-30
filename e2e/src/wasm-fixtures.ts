import { execFile } from "node:child_process";
import { createHash, randomBytes } from "node:crypto";
import fs from "node:fs";
import fsp from "node:fs/promises";
import { request, type IncomingMessage } from "node:http";
import type { Duplex } from "node:stream";
import os from "node:os";
import path from "node:path";
import { promisify } from "node:util";
import { arr, obj, ok, str, type JsonObject } from "./assert.ts";
import { expectJson, expectStatus, type HttpClient } from "./http.ts";

const execFileAsync = promisify(execFile);

export type WasmLang = "go" | "ts" | "rust";

export type WasmFixture = {
  readonly lang: WasmLang;
  readonly bytes: Buffer;
  readonly sha256: string;
  readonly durationMs: number;
  readonly cached: boolean;
};

export type WasmFixtures = Record<WasmLang, WasmFixture>;

export type WasmAsset = {
  readonly path: string;
  readonly content: Buffer;
  readonly contentType: string;
};

export type AppHttpReply = {
  readonly status: number;
  readonly headers: IncomingMessage["headers"];
  readonly bytes: Buffer;
  readonly body: string;
};

const fixturesRoot = path.resolve(import.meta.dirname, "../fixtures/wasm");

const cacheRoot = (): string =>
  path.join(
    process.env["TS_BUILD_CACHE"] && process.env["TS_BUILD_CACHE"] !== "off"
      ? process.env["TS_BUILD_CACHE"]
      : path.join(process.env["XDG_CACHE_HOME"] || path.join(os.homedir(), ".cache"), "terrascale", "build"),
    "wasm-fixtures",
  );

export const sha256Hex = (data: Buffer | string): string =>
  createHash("sha256").update(data).digest("hex");

function leb(value: number): Buffer {
  const bytes: number[] = [];
  let n = value >>> 0;
  do {
    const low = n & 0x7f;
    n >>>= 7;
    bytes.push(n === 0 ? low : low | 0x80);
  } while (n !== 0);
  return Buffer.from(bytes);
}

export function withWasmMarker(moduleBytes: Buffer, marker: string): Buffer {
  const label = Buffer.from("e2e-release");
  const content = Buffer.concat([leb(label.length), label, Buffer.from(marker)]);
  return Buffer.concat([moduleBytes, Buffer.from([0]), leb(content.length), content]);
}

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

function fixtureDigest(lang: WasmLang, toolTag: string): string {
  const dir = path.join(fixturesRoot, lang);
  const hash = createHash("sha256");
  hash.update(`lang=${lang}\ntool=${toolTag}\n`);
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

async function compileGo(outFile: string): Promise<void> {
  const cwd = path.join(fixturesRoot, "go");
  await execFileAsync(
    "go",
    ["build", "-buildmode=c-shared", "-ldflags=-s -w", "-o", outFile, "."],
    { cwd, env: { ...process.env, GOOS: "wasip1", GOARCH: "wasm" }, timeout: 120_000 },
  );
}

const tsSdk = path.resolve(fixturesRoot, "../../../sdk/guest-ts");

export function guestTsDigest(): string {
  const hash = createHash("sha256").update(process.versions.bun ?? "bun");
  for (const folder of ["scripts", "src"]) {
    for (const file of collectFiles(path.join(tsSdk, folder))) {
      hash.update(path.relative(tsSdk, file)).update(fs.readFileSync(file));
    }
  }
  return hash.digest("hex");
}

export async function compileGuestTs(cwd: string, outFile: string): Promise<void> {
  const tempDir = await fsp.mkdtemp(path.join(os.tmpdir(), "terrascale-wasm-ts-"));
  try {
    await execFileAsync(
      "bun",
      [path.join(tsSdk, "scripts", "ts-app-build.ts"), "--entry", "src/index.ts", "--out", outFile,
        "--dts", path.join(tempDir, "plugin.d.ts"), "--js-out", path.join(tempDir, "index.js"), "--skip-typecheck"],
      { cwd, timeout: 60_000 },
    );
  } finally {
    await fsp.rm(tempDir, { recursive: true, force: true });
  }
}

async function compileRust(outFile: string): Promise<void> {
  const cwd = path.join(fixturesRoot, "rust");
  const targetDir = path.join(cacheRoot(), "rust-target");
  const stageDir = path.join(cacheRoot(), "rust-stage");
  await fsp.mkdir(targetDir, { recursive: true });
  await fsp.mkdir(path.join(stageDir, "src"), { recursive: true });
  await fsp.copyFile(path.join(cwd, "Cargo.toml"), path.join(stageDir, "Cargo.toml"));
  await fsp.copyFile(path.join(cwd, "src", "lib.rs"), path.join(stageDir, "src", "lib.rs"));
  const existingLock = path.join(cwd, "Cargo.lock");
  if (fs.existsSync(existingLock)) {
    await fsp.copyFile(existingLock, path.join(stageDir, "Cargo.lock"));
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
  const built = path.join(targetDir, "wasm32-wasip1", "release", "terrascale_e2e_wasm_rust.wasm");
  await fsp.copyFile(built, outFile);
}

export async function buildWasmFixture(lang: WasmLang): Promise<WasmFixture> {
  const started = Date.now();
  const cacheDisabled = process.env["TS_BUILD_CACHE"] === "off";
  const toolTag = lang === "ts" ? guestTsDigest() : lang === "go" ? "go-wasip1" : "rust-wasip1";
  const digest = fixtureDigest(lang, toolTag);
  const dir = cacheRoot();
  const cachedFile = path.join(dir, `${lang}-${digest}.wasm`);
  if (!cacheDisabled && fs.existsSync(cachedFile)) {
    const bytes = await fsp.readFile(cachedFile);
    return { lang, bytes, sha256: sha256Hex(bytes), durationMs: Date.now() - started, cached: true };
  }
  await fsp.mkdir(dir, { recursive: true });
  const tmpFile = `${cachedFile}.${process.pid}.${Date.now()}.tmp`;
  try {
    if (lang === "go") {
      await compileGo(tmpFile);
    } else if (lang === "ts") {
      await compileGuestTs(path.join(fixturesRoot, "ts"), tmpFile);
    } else {
      await compileRust(tmpFile);
    }
    const bytes = await fsp.readFile(tmpFile);
    ok(
      bytes.length >= 8 && bytes.subarray(0, 8).equals(Buffer.from([0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00])),
      `${lang} fixture did not emit a core WebAssembly module`,
    );
    await fsp.rename(tmpFile, cachedFile);
    return { lang, bytes, sha256: sha256Hex(bytes), durationMs: Date.now() - started, cached: false };
  } finally {
    await fsp.rm(tmpFile, { force: true }).catch(() => undefined);
  }
}

export async function prepareWasmFixtures(): Promise<PromiseSettledResult<WasmFixtures>> {
  try {
    const [go, ts, rust] = await Promise.all([
      buildWasmFixture("go"),
      buildWasmFixture("ts"),
      buildWasmFixture("rust"),
    ]);
    return { status: "fulfilled", value: { go, ts, rust } };
  } catch (reason) {
    return { status: "rejected", reason };
  }
}

export async function deployWasmRelease(
  http: HttpClient,
  token: string,
  projectId: string,
  appName: string,
  moduleBytes: Buffer,
  manifest: JsonObject,
  options: { readonly assets?: readonly WasmAsset[]; readonly expectedVersion?: string; readonly createOnly?: boolean; readonly releaseOn?: HttpClient } = {},
): Promise<{ readonly version: string; readonly url: URL; readonly raw: JsonObject }> {
  const appPath = `/projects/${projectId}/apps/${appName}`;
  const moduleSha = sha256Hex(moduleBytes);
  const assets = options.assets ?? [];
  const blobs = new Map<string, Buffer>([[moduleSha, moduleBytes]]);
  const assetEntries = assets.map((asset) => {
    const digest = sha256Hex(asset.content);
    blobs.set(digest, asset.content);
    return {
      path: asset.path,
      sha256: digest,
      contentType: asset.contentType,
      bytes: asset.content.length,
    };
  });
  const missingResp = expectJson(
    await http.post(`${appPath}/blobs/missing`, { digests: [...blobs.keys()] }, { token }),
    200,
    `check missing blobs for ${appName}`,
  );
  const missing = arr(missingResp["missing"], "missing blobs").map((entry) => str(entry, "blob digest"));
  for (const digest of missing) {
    const content = blobs.get(digest);
    ok(content !== undefined, `server asked for unknown blob digest ${digest}`);
    const put = await http.send("PUT", `${appPath}/blobs/${digest}`, {
      token,
      body: content,
      contentType: "application/octet-stream",
      timeoutMs: 90_000,
    });
    expectStatus(put, 200, `upload blob ${digest.slice(0, 12)} for ${appName}`);
  }
  const releaseBody: Record<string, unknown> = {
    manifest,
    module: moduleSha,
    ...(assetEntries.length > 0 ? { assets: assetEntries } : {}),
    ...(options.expectedVersion !== undefined ? { expectedVersion: options.expectedVersion } : {}),
    ...(options.createOnly !== undefined ? { createOnly: options.createOnly } : {}),
  };
  const released = expectJson(await (options.releaseOn ?? http).post(`${appPath}/releases`, releaseBody, { token, timeoutMs: 90_000 }), 200, `create release for ${appName}`);
  return {
    version: str(released["version"], "release version"),
    url: new URL(str(released["url"], "release url")),
    raw: released,
  };
}

export function sendToApp(
  baseUrl: string,
  origin: URL,
  method: string,
  route: string,
  options: { readonly body?: Buffer | string; readonly headers?: Readonly<Record<string, string>>; readonly timeoutMs?: number } = {},
): Promise<AppHttpReply> {
  const payload = options.body === undefined
    ? undefined
    : typeof options.body === "string" ? Buffer.from(options.body) : options.body;
  const headers: Record<string, string> = { Host: origin.host, ...options.headers };
  if (method !== "GET" && method !== "HEAD" && headers["Origin"] === undefined && headers["origin"] === undefined) {
    headers["Origin"] = origin.origin;
  }
  if (payload !== undefined) {
    headers["Content-Length"] = String(payload.length);
  }
  return new Promise<AppHttpReply>((resolve, reject) => {
    const req = request(
      baseUrl + route,
      { method, headers, signal: AbortSignal.timeout(options.timeoutMs ?? 20_000) },
      (res) => {
        const chunks: Buffer[] = [];
        res.on("data", (chunk: Buffer) => chunks.push(chunk));
        res.on("end", () => {
          const bytes = Buffer.concat(chunks);
          resolve({ status: res.statusCode ?? 0, headers: res.headers, bytes, body: bytes.toString("utf8") });
        });
        res.on("error", reject);
      },
    );
    req.on("error", reject);
    if (payload !== undefined) {
      req.write(payload);
    }
    req.end();
  });
}

export async function uploadMultipartStream(
  baseUrl: string,
  origin: URL,
  route: string,
  fieldName: string,
  fileName: string,
  totalBytes: number,
  extraHeaders: Readonly<Record<string, string>> = {},
  timeoutMs = 30_000,
): Promise<{ readonly reply: AppHttpReply; readonly sha256: string }> {
  const boundary = `ts-e2e-${randomBytes(8).toString("hex")}`;
  const head = Buffer.from(
    `--${boundary}\r\n`
    + `Content-Disposition: form-data; name="${fieldName}"; filename="${fileName}"\r\n`
    + `Content-Type: application/octet-stream\r\n\r\n`,
  );
  const tail = Buffer.from(`\r\n--${boundary}--\r\n`);
  const contentLength = head.length + totalBytes + tail.length;
  const pattern = Buffer.alloc(1024 * 1024);
  for (let i = 0; i < pattern.length; i += 1) {
    pattern[i] = (i * 31 + 7) & 0xff;
  }
  const hasher = createHash("sha256");

  const reply = await new Promise<AppHttpReply>((resolve, reject) => {
    const headers: Record<string, string> = {
      Host: origin.host,
      Origin: origin.origin,
      "Content-Type": `multipart/form-data; boundary=${boundary}`,
      "Content-Length": String(contentLength),
      ...extraHeaders,
    };
    const req = request(baseUrl + route, { method: "POST", headers, signal: AbortSignal.timeout(timeoutMs) }, (res) => {
      const chunks: Buffer[] = [];
      res.on("data", (chunk: Buffer) => chunks.push(chunk));
      res.on("end", () => {
        const bytes = Buffer.concat(chunks);
        resolve({ status: res.statusCode ?? 0, headers: res.headers, bytes, body: bytes.toString("utf8") });
      });
      res.on("error", reject);
    });
    req.on("error", reject);
    req.write(head);
    let remaining = totalBytes;
    const pump = (): void => {
      while (remaining > 0) {
        const size = Math.min(remaining, pattern.length);
        const slice = size === pattern.length ? pattern : pattern.subarray(0, size);
        hasher.update(slice);
        remaining -= size;
        if (!req.write(slice)) {
          req.once("drain", pump);
          return;
        }
      }
      req.end(tail);
    };
    pump();
  });

  return { reply, sha256: hasher.digest("hex") };
}

export class RawWebSocket {
  readonly #socket: Duplex;
  readonly #messages: string[] = [];
  readonly #waiters: ((value: string | Error) => void)[] = [];
  #buffer: Buffer = Buffer.alloc(0);
  #closed = false;

  private constructor(socket: Duplex, initial: Buffer) {
    this.#socket = socket;
    if (initial.length > 0) {
      this.#onData(initial);
    }
    socket.on("data", (chunk: Buffer) => this.#onData(chunk));
    socket.on("close", () => this.#closeWith(new Error("socket closed")));
    socket.on("error", (err) => this.#closeWith(err));
  }

  static connect(
    baseUrl: string,
    origin: URL,
    route: string,
    extraHeaders: Readonly<Record<string, string>> = {},
    timeoutMs = 5_000,
  ): Promise<RawWebSocket> {
    const key = randomBytes(16).toString("base64");
    const expectedAccept = createHash("sha1").update(`${key}258EAFA5-E914-47DA-95CA-C5AB0DC85B11`).digest("base64");
    return new Promise<RawWebSocket>((resolve, reject) => {
      const req = request(baseUrl + route, {
        method: "GET",
        headers: {
          Host: origin.host,
          Origin: origin.origin,
          Connection: "Upgrade",
          Upgrade: "websocket",
          "Sec-WebSocket-Key": key,
          "Sec-WebSocket-Version": "13",
          ...extraHeaders,
        },
        signal: AbortSignal.timeout(timeoutMs),
      });
      req.on("upgrade", (res, socket, head) => {
        if (res.headers["sec-websocket-accept"] !== expectedAccept) {
          socket.destroy();
          reject(new Error(`invalid Sec-WebSocket-Accept header on ${route}`));
          return;
        }
        resolve(new RawWebSocket(socket, head));
      });
      req.on("response", (res) => {
        const chunks: Buffer[] = [];
        res.on("data", (c: Buffer) => chunks.push(c));
        res.on("end", () => reject(new Error(`WebSocket upgrade rejected with HTTP ${res.statusCode}: ${Buffer.concat(chunks).toString("utf8").slice(0, 200)}`)));
      });
      req.on("error", reject);
      req.end();
    });
  }

  sendText(text: string): void {
    const payload = Buffer.from(text, "utf8");
    const mask = randomBytes(4);
    let header: Buffer;
    if (payload.length < 126) {
      header = Buffer.from([0x81, 0x80 | payload.length]);
    } else if (payload.length < 65536) {
      header = Buffer.alloc(4);
      header[0] = 0x81;
      header[1] = 0x80 | 126;
      header.writeUInt16BE(payload.length, 2);
    } else {
      header = Buffer.alloc(10);
      header[0] = 0x81;
      header[1] = 0x80 | 127;
      header.writeBigUInt64BE(BigInt(payload.length), 2);
    }
    const masked = Buffer.alloc(payload.length);
    for (let i = 0; i < payload.length; i += 1) {
      masked[i] = (payload[i] ?? 0) ^ (mask[i % 4] ?? 0);
    }
    this.#socket.write(Buffer.concat([header, mask, masked]));
  }

  nextMessage(label: string, timeoutMs = 4_000): Promise<string> {
    const queued = this.#messages.shift();
    if (queued !== undefined) {
      return Promise.resolve(queued);
    }
    if (this.#closed) {
      return Promise.reject(new Error(`${label}: socket already closed`));
    }
    return new Promise<string>((resolve, reject) => {
      const timer = setTimeout(() => {
        const idx = this.#waiters.indexOf(onValue);
        if (idx >= 0) this.#waiters.splice(idx, 1);
        reject(new Error(`${label}: timed out waiting for socket message after ${timeoutMs}ms`));
      }, timeoutMs);
      const onValue = (value: string | Error): void => {
        clearTimeout(timer);
        if (value instanceof Error) {
          reject(new Error(`${label}: ${value.message}`));
        } else {
          resolve(value);
        }
      };
      this.#waiters.push(onValue);
    });
  }

  close(): void {
    if (this.#closed) return;
    this.#closed = true;
    const mask = randomBytes(4);
    this.#socket.write(Buffer.concat([Buffer.from([0x88, 0x80]), mask]));
    this.#socket.end();
  }

  #onData(chunk: Buffer): void {
    this.#buffer = Buffer.concat([this.#buffer, chunk]);
    for (;;) {
      if (this.#buffer.length < 2) return;
      const b0 = this.#buffer[0] ?? 0;
      const b1 = this.#buffer[1] ?? 0;
      const opcode = b0 & 0x0f;
      const masked = (b1 & 0x80) !== 0;
      let length = b1 & 0x7f;
      let offset = 2;
      if (length === 126) {
        if (this.#buffer.length < 4) return;
        length = this.#buffer.readUInt16BE(2);
        offset = 4;
      } else if (length === 127) {
        if (this.#buffer.length < 10) return;
        length = Number(this.#buffer.readBigUInt64BE(2));
        offset = 10;
      }
      if (masked) offset += 4;
      if (this.#buffer.length < offset + length) return;
      const payload = Buffer.from(this.#buffer.subarray(offset, offset + length));
      this.#buffer = this.#buffer.subarray(offset + length);
      if (opcode === 0x08) {
        this.#closeWith(new Error("server closed socket"));
        return;
      }
      if (opcode === 0x01 || opcode === 0x02) {
        const message = payload.toString("utf8");
        const waiter = this.#waiters.shift();
        if (waiter !== undefined) {
          waiter(message);
        } else {
          this.#messages.push(message);
        }
      }
    }
  }

  #closeWith(error: Error): void {
    if (this.#closed) return;
    this.#closed = true;
    while (this.#waiters.length > 0) {
      this.#waiters.shift()?.(error);
    }
  }
}

export function parseJsonReply(reply: AppHttpReply, expectedStatus: number, label: string): JsonObject {
  ok(reply.status === expectedStatus, `${label}: expected HTTP ${expectedStatus} but got ${reply.status}: ${reply.body.slice(0, 300)}`);
  return obj(JSON.parse(reply.body), label);
}
