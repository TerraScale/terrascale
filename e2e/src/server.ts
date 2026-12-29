import { spawn, spawnSync, type ChildProcess } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { CloudflarePurgeCapture } from "./cf-purge.ts";
import { PaymentProvidersMock } from "./payment-providers.ts";
import { reservePorts, type PortReservation } from "./ports.ts";

export { reservePorts };

const e2eRoot = path.resolve(import.meta.dirname, "..");
const repoRoot = path.resolve(e2eRoot, "..");
const serverProject = path.join(repoRoot, "src", "TerraScale.Server", "TerraScale.Server.csproj");
const releaseDir = path.join(repoRoot, "src", "TerraScale.Server", "bin", "Release");
const binaryName = process.platform === "win32" ? "TerraScale.Server.exe" : "TerraScale.Server";

export const cliDll = path.join(repoRoot, "tools", "TerraScale.Cli", "bin", "Release", "net11.0", "ts.dll");

export const containerAllowlistFile = (dataDir: string): string => path.join(dataDir, "containers.json");

export const containerLedgerFile = (dataDir: string): string => path.join(dataDir, "containers", "releases.db");

export const containerRegistryDir = (dataDir: string): string => path.join(dataDir, "registry");

export const containerRegistryHost = "registry.example.com";

export const serverIdentity = { region: "local", node: "local-e2e" } as const;

export const PLATFORM_OWNER_EMAIL = "platform-owner@terrascale.test";

export const startLimitMs = 90_000;

export const serverLimits = {
  authRateLimitPerMinute: 300,
  maxObjectBytes: 1_048_576,
  stripeWebhookSecret: "whsec_terrascale_e2e_webhook_secret",
  stripeHobbyPriceId: "price_terrascale_e2e_hobby",
  stripeEnterprisePriceId: "price_terrascale_e2e_enterprise",
  stripeProPriceId: "price_terrascale_e2e_pro",
  infinitePayHandle: "terrascale_e2e",
  infinitePayApiKey: "inchk_terrascale_e2e_key",
  mercadoPagoAccessToken: "TEST-terrascale-e2e-mp-token",
  mercadoPagoWebhookSecret: "mp_e2e_webhook_secret_0123456789abcdef",
  polarAccessToken: "polar_oat_terrascale_e2e",
  polarWebhookSecret: "polar_whs_dGVycmFzY2FsZV9lMmVfcG9sYXJfc2VjcmV0XzAxMjM0NTY=",
  polarHobbyProductId: "prod_polar_e2e_hobby",
  polarProProductId: "prod_polar_e2e_pro",
} as const;

export const serverFeatures = {
  tieredEnabled: "true",
  metricsFlushIntervalSeconds: 1,
  webhooksAllowLoopback: "true",
  appAuthMinRefreshSeconds: 1,
  liveWatermarkIntervalMs: 250,
  edgeReadSigningKey: "ts_e2e_edge_read_signing_key_0123456789abcdef",
  cloudflareZoneId: "zone_terrascale_e2e",
  cloudflarePurgeToken: "cf_purge_token_terrascale_e2e",
  readCdnTtlSeconds: 60,
  readCdnSwrSeconds: 300,
} as const;

export class LogBuffer {
  readonly #lines: string[] = [];
  readonly #capacity: number;
  #partial = "";

  constructor(capacity: number) {
    this.#capacity = capacity;
  }

  push(stream: string, chunk: Buffer): void {
    const text = this.#partial + chunk.toString("utf8");
    const parts = text.split(/\r?\n/);
    this.#partial = parts.pop() ?? "";
    for (const line of parts) {
      this.#append(`[${stream}] ${line}`);
    }
  }

  #append(line: string): void {
    this.#lines.push(line);
    if (this.#lines.length > this.#capacity) {
      this.#lines.splice(0, this.#lines.length - this.#capacity);
    }
  }

  dump(): string {
    const tail = this.#partial.length > 0 ? [...this.#lines, `[partial] ${this.#partial}`] : this.#lines;
    return tail.length === 0 ? "(no server output captured)" : tail.join("\n");
  }
}

const buildInputs = new Set([".cs", ".razor", ".csproj"]);
const skippedDirs = new Set(["bin", "obj", "node_modules"]);

type Stamp = { readonly file: string; readonly mtimeMs: number };

const newest = (dir: string, accept: (name: string) => boolean, recurse: boolean): Stamp | undefined => {
  let best: Stamp | undefined;
  for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
    const full = path.join(dir, entry.name);
    const candidate = entry.isDirectory()
      ? (recurse && !skippedDirs.has(entry.name) ? newest(full, accept, recurse) : undefined)
      : entry.isFile() && accept(entry.name) ? { file: full, mtimeMs: fs.statSync(full).mtimeMs } : undefined;
    if (candidate !== undefined && (best === undefined || candidate.mtimeMs > best.mtimeMs)) {
      best = candidate;
    }
  }
  return best;
};

const findBuiltBinary = (): string | undefined => {
  if (!fs.existsSync(releaseDir)) {
    return undefined;
  }
  const candidates = fs
    .readdirSync(releaseDir, { withFileTypes: true })
    .filter((entry) => entry.isDirectory())
    .map((entry) => path.join(releaseDir, entry.name, binaryName))
    .filter((candidate) => fs.existsSync(candidate));
  if (candidates.length > 1) {
    throw new Error(`found ${candidates.length} server builds (${candidates.join(", ")}); remove the stale ones or set TS_SERVER_BIN`);
  }
  return candidates[0];
};

const serverProjectDirs = (): string[] => {
  const projectDir = path.dirname(serverProject);
  const references = [...fs.readFileSync(serverProject, "utf8").matchAll(/<ProjectReference Include="([^"]+)"/g)]
    .map((match) => path.dirname(path.resolve(projectDir, (match[1] ?? "").replaceAll("\\", "/"))));
  return [projectDir, ...references];
};

const requireFresh = (binary: string): string => {
  const output = newest(path.dirname(binary), () => true, false);
  const source = serverProjectDirs()
    .map((dir) => newest(dir, (name) => buildInputs.has(path.extname(name)), true))
    .reduce<Stamp | undefined>((best, next) => (next !== undefined && (best === undefined || next.mtimeMs > best.mtimeMs) ? next : best), undefined);
  if (output !== undefined && source !== undefined && source.mtimeMs > output.mtimeMs) {
    throw new Error(
      `server build ${path.relative(repoRoot, path.dirname(binary))} (${new Date(output.mtimeMs).toISOString()}) is older than ${path.relative(repoRoot, source.file)} (${new Date(source.mtimeMs).toISOString()}); run "dotnet build TerraScale.slnx -c Release" or set TS_SERVER_BIN`,
    );
  }
  return binary;
};

export function resolveServerBinary(): string {
  const fromEnv = process.env["TS_SERVER_BIN"];
  if (fromEnv !== undefined && fromEnv.length > 0) {
    const resolved = path.resolve(fromEnv);
    if (!fs.existsSync(resolved)) {
      throw new Error(`TS_SERVER_BIN points to a missing file: ${resolved}`);
    }
    return resolved;
  }
  const existing = findBuiltBinary();
  if (existing !== undefined) {
    return requireFresh(existing);
  }
  console.log(`building ${path.relative(repoRoot, serverProject)} (Release)`);
  const build = spawnSync("dotnet", ["build", serverProject, "-c", "Release", "--nologo"], {
    cwd: repoRoot,
    stdio: "inherit",
  });
  if (build.error !== undefined) {
    throw new Error(`dotnet build could not start: ${build.error.message}`);
  }
  if (build.status !== 0) {
    throw new Error(`dotnet build failed with exit code ${build.status}`);
  }
  const built = findBuiltBinary();
  if (built === undefined) {
    throw new Error(`dotnet build succeeded but no ${binaryName} was found under ${releaseDir}`);
  }
  return requireFresh(built);
}

export function resolveDotnetRoot(): string | undefined {
  const listed = spawnSync("dotnet", ["--list-runtimes"], { encoding: "utf8" });
  if (listed.error !== undefined || listed.status !== 0) {
    return undefined;
  }
  const roots = listed.stdout
    .split(/\r?\n/)
    .map((line) => /^Microsoft\.NETCore\.App \S+ \[(.+)\]$/.exec(line.trim())?.[1])
    .filter((dir): dir is string => dir !== undefined)
    .map((dir) => path.dirname(path.dirname(dir)));
  return roots.at(-1);
}

const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

const waitForExit = (child: ChildProcess, timeoutMs: number): Promise<boolean> => {
  if (child.exitCode !== null || child.signalCode !== null) {
    return Promise.resolve(true);
  }
  return new Promise((resolve) => {
    const timer = setTimeout(() => {
      child.off("exit", onExit);
      resolve(false);
    }, timeoutMs);
    const onExit = (): void => {
      clearTimeout(timer);
      resolve(true);
    };
    child.once("exit", onExit);
  });
};

export class ServerProcess {
  readonly baseUrl: string;
  readonly port: number;
  readonly dataDir: string;
  readonly s3Dir: string;
  readonly mailDir: string;
  readonly purgeCapture: CloudflarePurgeCapture;
  readonly paymentProviders: PaymentProvidersMock;
  readonly binary: string;
  readonly logs = new LogBuffer(400);
  readonly #reservation: PortReservation;
  #child: ChildProcess | undefined;
  #exitReason: string | undefined;
  #stopped = false;

  readonly dotnetRoot: string | undefined;

  private constructor(
    binary: string,
    reservation: PortReservation,
    port: number,
    dataDir: string,
    s3Dir: string,
    mailDir: string,
    purgeCapture: CloudflarePurgeCapture,
    paymentProviders: PaymentProvidersMock,
    dotnetRoot: string | undefined,
  ) {
    this.binary = binary;
    this.dotnetRoot = dotnetRoot;
    this.#reservation = reservation;
    this.port = port;
    this.dataDir = dataDir;
    this.s3Dir = s3Dir;
    this.mailDir = mailDir;
    this.purgeCapture = purgeCapture;
    this.paymentProviders = paymentProviders;
    this.baseUrl = `http://127.0.0.1:${port}`;
  }

  static async create(binary: string): Promise<ServerProcess> {
    const reservation = await reservePorts(1);
    const [port] = reservation.ports;
    if (port === undefined) {
      await reservation.release();
      throw new Error("port reservation returned no port");
    }
    const purgeCapture = await CloudflarePurgeCapture.start();
    const paymentProviders = await PaymentProvidersMock.start();
    const dataDir = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-e2e-"));
    fs.writeFileSync(path.join(dataDir, "app-routes.json"), "[]");
    fs.writeFileSync(containerAllowlistFile(dataDir), JSON.stringify({ services: [] }));
    const s3Dir = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-e2e-s3-"));
    const mailDir = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-e2e-mail-"));
    return new ServerProcess(binary, reservation, port, dataDir, s3Dir, mailDir, purgeCapture, paymentProviders, resolveDotnetRoot());
  }

  start(extraEnv?: Record<string, string>, launcher?: readonly [string, ...string[]]): void {
    const env: NodeJS.ProcessEnv = { ...process.env };
    const scrubbedPrefixes = ["TS_S3_", "TS_TIERED_", "TS_WEBHOOKS_", "TS_METRICS_", "TS_SMTP_", "TS_MAIL_", "TS_CF_", "TS_EDGE_", "TS_READ_CDN_", "TS_CONTAINER_REGISTRY_", "TS_INFINITEPAY_", "TS_MERCADOPAGO_", "TS_POLAR_", "TS_BILLING_PRICE_"];
    for (const key of Object.keys(env)) {
      if (scrubbedPrefixes.some((prefix) => key.startsWith(prefix))) {
        delete env[key];
      }
    }
    for (const key of ["TS_MASTER_KEY", "TS_MASTER_KEY_FILE", "TS_PEERS", "TS_STRIPE_SECRET_KEY", "TS_BACKUPS_DIR", "TS_PLATFORM_OWNER_EMAIL"]) {
      delete env[key];
    }
    Object.assign(env, {
      TS_PORT: String(this.port),
      TS_DATA_DIR: this.dataDir,
      TS_PUBLIC_URL: this.baseUrl,
      TS_LOCAL_DEV: "true",
      TS_APPS_DOMAIN: "localhost",
      TS_APP_ROUTES_FILE: path.join(this.dataDir, "app-routes.json"),
      TS_CONTAINERS_ALLOWLIST: containerAllowlistFile(this.dataDir),
      TS_CONTAINERS_LEDGER: containerLedgerFile(this.dataDir),
      TS_CONTAINER_REGISTRY_DIR: containerRegistryDir(this.dataDir),
      TS_CONTAINER_REGISTRY_HOST: containerRegistryHost,
      TS_REGION: serverIdentity.region,
      TS_NODE: serverIdentity.node,
      TS_AUTH_RATE_LIMIT_PER_MINUTE: String(serverLimits.authRateLimitPerMinute),
      TS_MAX_OBJECT_BYTES: String(serverLimits.maxObjectBytes),
      TS_REQUEST_OVERAGE_INVOICING: "preview",
      TS_STRIPE_WEBHOOK_SECRET: serverLimits.stripeWebhookSecret,
      TS_STRIPE_PRICE_HOBBY: serverLimits.stripeHobbyPriceId,
      TS_STRIPE_PRICE_ENTERPRISE: serverLimits.stripeEnterprisePriceId,
      TS_STRIPE_PRICE_PRO: serverLimits.stripeProPriceId,
      TS_INFINITEPAY_HANDLE: serverLimits.infinitePayHandle,
      TS_INFINITEPAY_API_KEY: serverLimits.infinitePayApiKey,
      TS_INFINITEPAY_API_BASE: this.paymentProviders.baseUrl,
      TS_MERCADOPAGO_ACCESS_TOKEN: serverLimits.mercadoPagoAccessToken,
      TS_MERCADOPAGO_WEBHOOK_SECRET: serverLimits.mercadoPagoWebhookSecret,
      TS_MERCADOPAGO_SANDBOX: "true",
      TS_MERCADOPAGO_API_BASE: this.paymentProviders.baseUrl,
      TS_POLAR_ACCESS_TOKEN: serverLimits.polarAccessToken,
      TS_POLAR_WEBHOOK_SECRET: serverLimits.polarWebhookSecret,
      TS_POLAR_PRODUCT_HOBBY: serverLimits.polarHobbyProductId,
      TS_POLAR_PRODUCT_PRO: serverLimits.polarProProductId,
      TS_POLAR_SANDBOX: "true",
      TS_POLAR_API_BASE: this.paymentProviders.baseUrl,
      TS_S3_LOCAL_DIR: this.s3Dir,
      TS_TIERED_ENABLED: serverFeatures.tieredEnabled,
      TS_METRICS_FLUSH_INTERVAL_SECONDS: String(serverFeatures.metricsFlushIntervalSeconds),
      TS_WEBHOOKS_ALLOW_LOOPBACK: serverFeatures.webhooksAllowLoopback,
      TS_APP_AUTH_MIN_REFRESH_SECONDS: String(serverFeatures.appAuthMinRefreshSeconds),
      TS_LIVE_WATERMARK_INTERVAL_MS: String(serverFeatures.liveWatermarkIntervalMs),
      TS_SMTP_CAPTURE_DIR: this.mailDir,
      TS_PLATFORM_OWNER_EMAIL: PLATFORM_OWNER_EMAIL,
      TS_EDGE_READ_SIGNING_KEY: serverFeatures.edgeReadSigningKey,
      TS_CF_ZONE_ID: serverFeatures.cloudflareZoneId,
      TS_CF_PURGE_TOKEN: serverFeatures.cloudflarePurgeToken,
      TS_CF_PURGE_API_BASE_URL: this.purgeCapture.baseUrl,
      TS_READ_CDN_TTL_SECONDS: String(serverFeatures.readCdnTtlSeconds),
      TS_READ_CDN_SWR_SECONDS: String(serverFeatures.readCdnSwrSeconds),
      DOTNET_NOLOGO: "1",
    });
    if (extraEnv !== undefined) {
      Object.assign(env, extraEnv);
    }
    if (this.dotnetRoot !== undefined) {
      env["DOTNET_ROOT"] = this.dotnetRoot;
    }
    const child = spawn(launcher?.[0] ?? this.binary, launcher ? [...launcher.slice(1), this.binary] : [], {
      cwd: this.dataDir,
      env,
      stdio: ["ignore", "pipe", "pipe"],
    });
    child.stdout?.on("data", (chunk: Buffer) => this.logs.push("stdout", chunk));
    child.stderr?.on("data", (chunk: Buffer) => this.logs.push("stderr", chunk));
    child.on("error", (error) => {
      this.#exitReason = `spawn error: ${error.message}`;
    });
    child.on("exit", (code, signal) => {
      this.#exitReason ??= `exited with code ${code ?? "null"} signal ${signal ?? "null"}`;
    });
    this.#child = child;
  }

  async waitUntilReady(timeoutMs: number): Promise<void> {
    const deadline = Date.now() + timeoutMs;
    let lastError = "no response yet";
    while (Date.now() < deadline) {
      if (this.#exitReason !== undefined) {
        throw new Error(`server ${this.#exitReason} before becoming ready`);
      }
      try {
        const response = await fetch(`${this.baseUrl}/ready`, { signal: AbortSignal.timeout(1_000) });
        const text = await response.text();
        if (response.status === 200) {
          const body: unknown = JSON.parse(text);
          if (typeof body === "object" && body !== null && "status" in body && body.status === "ready") {
            return;
          }
        }
        lastError = `GET /ready -> ${response.status} ${text.slice(0, 200)}`;
      } catch (error) {
        lastError = error instanceof Error ? error.message : String(error);
      }
      await delay(100);
    }
    throw new Error(`server not ready after ${timeoutMs}ms (${lastError})`);
  }

  async restart(extraEnv?: Record<string, string>): Promise<void> {
    const child = this.#child;
    if (child !== undefined && child.exitCode === null && child.signalCode === null) {
      child.kill("SIGTERM");
      if (!(await waitForExit(child, 5_000))) {
        child.kill("SIGKILL");
        await waitForExit(child, 5_000);
      }
    }
    this.#child = undefined;
    this.#exitReason = undefined;
    this.start(extraEnv);
    await this.waitUntilReady(startLimitMs);
  }

  async stop(): Promise<void> {
    if (this.#stopped) {
      return;
    }
    this.#stopped = true;
    const child = this.#child;
    try {
      if (child !== undefined && child.exitCode === null && child.signalCode === null) {
        child.kill("SIGTERM");
        if (!(await waitForExit(child, 5_000))) {
          child.kill("SIGKILL");
          await waitForExit(child, 5_000);
        }
      }
    } finally {
      if (child === undefined || child.exitCode !== null || child.signalCode !== null) {
        await this.#reservation.release();
      }
      await this.purgeCapture.close();
      await this.paymentProviders.close();
      fs.rmSync(this.dataDir, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
      fs.rmSync(this.s3Dir, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
      fs.rmSync(this.mailDir, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
    }
  }
}
