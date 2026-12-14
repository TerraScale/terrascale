import { spawn, type ChildProcess } from "node:child_process";
import { createHmac, randomBytes, randomUUID } from "node:crypto";
import fs from "node:fs";
import net from "node:net";
import os from "node:os";
import path from "node:path";
import type { JsonObject, LatencyStats, ProcessSnapshot } from "./types.ts";

export const DISPOSABLE_SENTINEL = ".terrascale-tenant-scale-disposable";
export const STRIPE_WEBHOOK_SECRET = "whsec_terrascale_bench_secret";
export const STRIPE_PRO_PRICE_ID = "price_terrascale_bench_pro";
export const PEER_HEADER = "x-terrascale-peer-secret";
export const PLATFORM_OWNER_EMAIL = "bench-owner@terrascale.test";

export const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

export function createDisposableRoot(prefix: string): string {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), prefix));
  fs.writeFileSync(path.join(root, DISPOSABLE_SENTINEL), `created=${new Date().toISOString()}\npid=${process.pid}\n`);
  return root;
}

export function assertDisposableRoot(dir: string): void {
  const resolved = path.resolve(dir);
  const tmpRoot = path.resolve(os.tmpdir());
  if (!resolved.startsWith(tmpRoot + path.sep)) {
    throw new Error(`Refusing non-temp benchmark path: ${resolved}`);
  }
  let current = resolved;
  while (current.startsWith(tmpRoot + path.sep)) {
    if (fs.existsSync(path.join(current, DISPOSABLE_SENTINEL))) {
      return;
    }
    const parent = path.dirname(current);
    if (parent === current) {
      break;
    }
    current = parent;
  }
  throw new Error(`Refusing target without disposable sentinel: ${resolved}`);
}

export async function reservePorts(count: number): Promise<number[]> {
  const servers: net.Server[] = [];
  const ports: number[] = [];
  try {
    for (let i = 0; i < count; i++) {
      const srv = net.createServer();
      await new Promise<void>((resolve, reject) => {
        srv.once("error", reject);
        srv.listen(0, "127.0.0.1", () => resolve());
      });
      const address = srv.address();
      if (address === null || typeof address === "string") {
        throw new Error("Could not reserve TCP port");
      }
      ports.push(address.port);
      servers.push(srv);
    }
  } finally {
    await Promise.all(servers.map((srv) => new Promise<void>((resolve) => srv.close(() => resolve()))));
  }
  return ports;
}

export function computeLatencyStats(
  samplesMs: readonly number[],
  requestsPerOp: number,
  rowsReturned: number,
): LatencyStats {
  if (samplesMs.length === 0) {
    return { samples: 0, minMs: 0, p50Ms: 0, p95Ms: 0, maxMs: 0, meanMs: 0, requestsPerOp, rowsReturned };
  }
  const sorted = [...samplesMs].sort((a, b) => a - b);
  const sum = sorted.reduce((acc, value) => acc + value, 0);
  const pick = (ratio: number): number => {
    const idx = Math.min(sorted.length - 1, Math.max(0, Math.ceil(sorted.length * ratio) - 1));
    return roundMs(sorted[idx] ?? 0);
  };
  return {
    samples: sorted.length,
    minMs: roundMs(sorted[0] ?? 0),
    p50Ms: pick(0.5),
    p95Ms: pick(0.95),
    maxMs: roundMs(sorted[sorted.length - 1] ?? 0),
    meanMs: roundMs(sum / sorted.length),
    requestsPerOp,
    rowsReturned,
  };
}

export const roundMs = (value: number): number => Math.round(value * 100) / 100;

export type HttpReply = {
  readonly status: number;
  readonly text: string;
  readonly json: JsonObject | null;
  readonly headers: Headers;
};

export class BenchHttp {
  readonly baseUrl: string;

  constructor(baseUrl: string) {
    this.baseUrl = baseUrl.replace(/\/+$/, "");
  }

  async send(
    method: string,
    route: string,
    options?: {
      readonly token?: string;
      readonly headers?: Readonly<Record<string, string>>;
      readonly json?: unknown;
      readonly rawBody?: string;
      readonly timeoutMs?: number;
    },
  ): Promise<HttpReply> {
    const headers: Record<string, string> = { ...(options?.headers ?? {}) };
    if (options?.token !== undefined && options.token.length > 0) {
      headers["authorization"] = `Bearer ${options.token}`;
    }
    let body: string | undefined;
    if (options?.rawBody !== undefined) {
      body = options.rawBody;
    } else if (options?.json !== undefined) {
      headers["content-type"] = "application/json";
      body = JSON.stringify(options.json);
    }
    const init: RequestInit = { method, headers, signal: AbortSignal.timeout(options?.timeoutMs ?? 30_000) };
    if (body !== undefined) {
      init.body = body;
    }
    const res = await fetch(`${this.baseUrl}${route}`, init);
    const text = await res.text();
    let parsed: JsonObject | null = null;
    if (text.length > 0) {
      try {
        const value: unknown = JSON.parse(text);
        if (typeof value === "object" && value !== null && !Array.isArray(value)) {
          parsed = value as JsonObject;
        }
      } catch {
        parsed = null;
      }
    }
    return { status: res.status, text, json: parsed, headers: res.headers };
  }

  get(route: string, token?: string, headers?: Readonly<Record<string, string>>): Promise<HttpReply> {
    return this.send("GET", route, {
      ...(token !== undefined ? { token } : {}),
      ...(headers !== undefined ? { headers } : {}),
    });
  }

  post(
    route: string,
    json: unknown,
    token?: string,
    headers?: Readonly<Record<string, string>>,
    timeoutMs?: number,
  ): Promise<HttpReply> {
    return this.send("POST", route, {
      json,
      ...(token !== undefined ? { token } : {}),
      ...(headers !== undefined ? { headers } : {}),
      ...(timeoutMs !== undefined ? { timeoutMs } : {}),
    });
  }

  put(route: string, json: unknown, token?: string): Promise<HttpReply> {
    return this.send("PUT", route, { json, ...(token !== undefined ? { token } : {}) });
  }

  delete(route: string, token?: string): Promise<HttpReply> {
    return this.send("DELETE", route, { ...(token !== undefined ? { token } : {}) });
  }
}

export function expectJson(reply: HttpReply, status: number, label: string): JsonObject {
  if (reply.status !== status || reply.json === null) {
    throw new Error(`${label}: expected HTTP ${status}, got ${reply.status}: ${reply.text.slice(0, 400)}`);
  }
  return reply.json;
}

export async function waitForVerificationToken(mailDir: string, email: string, timeoutMs = 15_000): Promise<string> {
  const deadline = Date.now() + timeoutMs;
  const target = email.toLowerCase();
  while (Date.now() < deadline) {
    if (fs.existsSync(mailDir)) {
      const files = fs.readdirSync(mailDir).filter((name) => name.endsWith(".json")).sort();
      for (const file of files) {
        const content = fs.readFileSync(path.join(mailDir, file), "utf8");
        const parsed = JSON.parse(content) as { readonly to?: string; readonly text?: string; readonly html?: string };
        if (parsed.to?.toLowerCase() === target) {
          const text = `${parsed.text ?? ""}\n${parsed.html ?? ""}`;
          const match = /\/verify-email\?token=([A-Za-z0-9_-]+)/.exec(text);
          if (match?.[1] !== undefined) {
            return match[1];
          }
        }
      }
    }
    await delay(50);
  }
  throw new Error(`Timed out waiting for verification mail to ${email}`);
}

export async function upgradeUserToPro(http: BenchHttp, userId: string): Promise<void> {
  const now = Math.floor(Date.now() / 1000);
  const payload = JSON.stringify({
    id: `evt_${randomUUID().replaceAll("-", "")}`,
    object: "event",
    api_version: "2025-03-31.basil",
    created: now,
    livemode: false,
    pending_webhooks: 1,
    type: "customer.subscription.created",
    data: {
      object: {
        id: `sub_${randomUUID().replaceAll("-", "").slice(0, 14)}`,
        object: "subscription",
        customer: `cus_${randomUUID().replaceAll("-", "")}`,
        status: "active",
        cancel_at_period_end: false,
        metadata: { userId },
        items: {
          object: "list",
          data: [
            {
              id: `si_${randomUUID().replaceAll("-", "").slice(0, 14)}`,
              object: "subscription_item",
              current_period_start: now,
              current_period_end: now + 30 * 86_400,
              price: { id: STRIPE_PRO_PRICE_ID, object: "price" },
            },
          ],
        },
      },
    },
  });
  const sig = createHmac("sha256", STRIPE_WEBHOOK_SECRET).update(`${now}.${payload}`).digest("hex");
  const reply = await http.send("POST", "/billing/webhook", {
    rawBody: payload,
    headers: {
      "content-type": "application/json",
      "stripe-signature": `t=${now},v1=${sig}`,
    },
  });
  if (reply.status !== 200) {
    throw new Error(`Stripe Pro upgrade failed (${reply.status}): ${reply.text.slice(0, 300)}`);
  }
}

export type BenchServerOptions = {
  readonly serverDll: string;
  readonly rootDir: string;
  readonly name: string;
  readonly region: string;
  readonly port: number;
  readonly internalPort: number;
  readonly dataDir: string;
  readonly s3Dir: string;
  readonly mailDir: string;
  readonly peerSecret: string;
  readonly masterKeyFile: string;
  readonly peerSecretFile: string;
  readonly peersFile?: string;
  readonly extraEnv?: Readonly<Record<string, string>>;
};

const scrubbedPrefixes = ["TS_", "AWS_", "STRIPE_", "BUCKET_NAME", "SENTRY_"];

export class BenchServer {
  readonly options: BenchServerOptions;
  readonly baseUrl: string;
  readonly internalUrl: string;
  readonly http: BenchHttp;
  readonly internalHttp: BenchHttp;
  readonly #logs: string[] = [];
  #child: ChildProcess | undefined;
  #exitReason: string | undefined;

  constructor(options: BenchServerOptions) {
    assertDisposableRoot(options.rootDir);
    assertDisposableRoot(options.dataDir);
    this.options = options;
    this.baseUrl = `http://127.0.0.1:${options.port}`;
    this.internalUrl = `http://127.0.0.1:${options.internalPort}`;
    this.http = new BenchHttp(this.baseUrl);
    this.internalHttp = new BenchHttp(this.internalUrl);
  }

  get pid(): number {
    const pid = this.#child?.pid;
    if (pid === undefined) {
      throw new Error(`Server ${this.options.name} is not running`);
    }
    return pid;
  }

  dumpLogs(): string {
    return this.#logs.slice(-120).join("\n");
  }

  async startAndWaitReady(timeoutMs = 30_000): Promise<number> {
    const env: NodeJS.ProcessEnv = {};
    for (const [key, value] of Object.entries(process.env)) {
      if (!scrubbedPrefixes.some((prefix) => key.startsWith(prefix))) {
        env[key] = value;
      }
    }
    Object.assign(env, {
      TS_PORT: String(this.options.port),
      TS_INTERNAL_BIND: "127.0.0.1",
      TS_INTERNAL_PORT: String(this.options.internalPort),
      TS_DATA_DIR: this.options.dataDir,
      TS_PUBLIC_URL: this.baseUrl,
      TS_LOCAL_DEV: "true",
      TS_PLATFORM_SPLIT: "true",
      TS_REGION: this.options.region,
      TS_NODE: this.options.name,
      TS_S3_LOCAL_DIR: this.options.s3Dir,
      TS_TIERED_ENABLED: "true",
      TS_SMTP_CAPTURE_DIR: this.options.mailDir,
      TS_PLATFORM_OWNER_EMAIL: PLATFORM_OWNER_EMAIL,
      TS_MASTER_KEY_FILE: this.options.masterKeyFile,
      TS_PEER_SECRET_FILE: this.options.peerSecretFile,
      TS_STRIPE_WEBHOOK_SECRET: STRIPE_WEBHOOK_SECRET,
      TS_STRIPE_PRICE_PRO: STRIPE_PRO_PRICE_ID,
      TS_AUTH_RATE_LIMIT_PER_MINUTE: "60000",
      TS_METRICS_FLUSH_INTERVAL_SECONDS: "1",
      DOTNET_NOLOGO: "1",
      DOTNET_CLI_TELEMETRY_OPTOUT: "1",
      ...(this.options.peersFile !== undefined ? { TS_PEERS_FILE: this.options.peersFile } : {}),
      ...(this.options.extraEnv ?? {}),
    });

    this.#exitReason = undefined;
    const startedAt = performance.now();
    const binDir = path.dirname(this.options.serverDll);
    const child = spawn("dotnet", [this.options.serverDll], {
      cwd: binDir,
      env,
      stdio: ["ignore", "pipe", "pipe"],
    });
    const append = (tag: string, chunk: Buffer): void => {
      for (const line of chunk.toString("utf8").split(/\r?\n/)) {
        if (line.length > 0) {
          this.#logs.push(`[${tag}] ${line}`);
          if (this.#logs.length > 400) {
            this.#logs.shift();
          }
        }
      }
    };
    child.stdout?.on("data", (chunk: Buffer) => append("out", chunk));
    child.stderr?.on("data", (chunk: Buffer) => append("err", chunk));
    child.once("error", (err) => {
      this.#exitReason = `spawn error: ${err.message}`;
    });
    child.once("exit", (code, signal) => {
      this.#exitReason ??= `exited code=${String(code)} signal=${String(signal)}`;
    });
    this.#child = child;

    const deadline = Date.now() + timeoutMs;
    let lastError = "not polled";
    while (Date.now() < deadline) {
      if (this.#exitReason !== undefined) {
        throw new Error(`${this.options.name} ${this.#exitReason}\n${this.dumpLogs()}`);
      }
      try {
        const res = await fetch(`${this.baseUrl}/ready`, { signal: AbortSignal.timeout(1_000) });
        if (res.status === 200) {
          return roundMs(performance.now() - startedAt);
        }
        lastError = `HTTP ${res.status} ${(await res.text()).slice(0, 120)}`;
      } catch (err) {
        lastError = err instanceof Error ? err.message : String(err);
      }
      await delay(50);
    }
    throw new Error(`${this.options.name} not ready after ${timeoutMs}ms (${lastError})\n${this.dumpLogs()}`);
  }

  async stop(): Promise<void> {
    const child = this.#child;
    if (child === undefined || child.exitCode !== null || child.signalCode !== null) {
      this.#child = undefined;
      return;
    }
    child.kill("SIGTERM");
    const exited = await new Promise<boolean>((resolve) => {
      const timer = setTimeout(() => resolve(false), 5_000);
      child.once("exit", () => {
        clearTimeout(timer);
        resolve(true);
      });
    });
    if (!exited) {
      child.kill("SIGKILL");
      await new Promise<void>((resolve) => {
        const timer = setTimeout(() => resolve(), 3_000);
        child.once("exit", () => {
          clearTimeout(timer);
          resolve();
        });
      });
    }
    this.#child = undefined;
  }

  async captureSnapshot(): Promise<ProcessSnapshot> {
    const pid = this.pid;
    const rssBytes = readProcRssBytes(pid);
    const { fdCount, openDbFiles } = readProcFds(pid, this.options.dataDir);
    const metricsReply = await this.internalHttp.get("/internal/metrics", undefined, {
      [PEER_HEADER]: this.options.peerSecret,
    });
    const metrics = expectJson(metricsReply, 200, "GET /internal/metrics");
    const procObj = metrics["process"] as JsonObject | undefined;
    const engineObj = metrics["engine"] as JsonObject | undefined;
    const replObj = metrics["replication"] as JsonObject | undefined;
    return {
      rssBytes,
      workingSetBytes: Number(procObj?.["workingSetBytes"] ?? 0),
      fdCount,
      openDbFdCount: openDbFiles.length,
      openDbFiles,
      engineOpenDatabases: Number(engineObj?.["openDatabases"] ?? 0),
      diskDbFileCount: countDiskDbFiles(path.join(this.options.dataDir, "dbs")),
      activeReplicationDatabases: Number(replObj?.["activeDatabases"] ?? 0),
    };
  }
}

export function writeSecretFile(dir: string, fileName: string, secret?: string): { readonly path: string; readonly value: string } {
  assertDisposableRoot(dir);
  const value = secret ?? randomBytes(24).toString("hex");
  const full = path.join(dir, fileName);
  fs.writeFileSync(full, `${value}\n`, { mode: 0o600 });
  return { path: full, value };
}

export function countDiskDbFiles(dbsDir: string): number {
  if (!fs.existsSync(dbsDir)) {
    return 0;
  }
  let count = 0;
  const walk = (dir: string): void => {
    for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
      const full = path.join(dir, entry.name);
      if (entry.isDirectory()) {
        walk(full);
      } else if (entry.name.endsWith(".db")) {
        count++;
      }
    }
  };
  walk(dbsDir);
  return count;
}

export function findDbFileByPrefix(dbsDir: string, prefix: string): string | undefined {
  if (!fs.existsSync(dbsDir)) {
    return undefined;
  }
  const stack = [dbsDir];
  while (stack.length > 0) {
    const dir = stack.pop();
    if (dir === undefined) {
      continue;
    }
    for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
      const full = path.join(dir, entry.name);
      if (entry.isDirectory()) {
        stack.push(full);
      } else if (entry.name === `${prefix}.db`) {
        return full;
      }
    }
  }
  return undefined;
}

function readProcRssBytes(pid: number): number {
  try {
    const status = fs.readFileSync(`/proc/${pid}/status`, "utf8");
    const match = /^VmRSS:\s+(\d+)\s+kB$/m.exec(status);
    if (match?.[1] !== undefined) {
      return Number(match[1]) * 1024;
    }
  } catch {
    return 0;
  }
  return 0;
}

function readProcFds(pid: number, dataDir: string): { readonly fdCount: number; readonly openDbFiles: readonly string[] } {
  const fdDir = `/proc/${pid}/fd`;
  const normalizedRoot = path.resolve(dataDir);
  const openSet = new Set<string>();
  let fdCount = 0;
  try {
    const entries = fs.readdirSync(fdDir);
    fdCount = entries.length;
    for (const entry of entries) {
      try {
        const target = fs.readlinkSync(path.join(fdDir, entry));
        if (target.startsWith(normalizedRoot) && target.endsWith(".db")) {
          openSet.add(path.relative(normalizedRoot, target));
        }
      } catch {
        continue;
      }
    }
  } catch {
    return { fdCount: 0, openDbFiles: [] };
  }
  return { fdCount, openDbFiles: [...openSet].sort() };
}
