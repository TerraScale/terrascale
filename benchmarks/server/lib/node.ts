import { spawn, type ChildProcess } from "node:child_process";
import fs from "node:fs";
import net from "node:net";
import path from "node:path";

export type Snapshot = {
  readonly instructions: number;
  readonly allocated: number;
  readonly gen0: number;
  readonly gen1: number;
  readonly gen2: number;
  readonly pauseMs: number;
  readonly heap: number;
  readonly userMs: number;
  readonly systemMs: number;
  readonly contention: number;
  readonly jitted: number;
  readonly writtenBytes: number;
};

export type NodeOptions = {
  readonly name: string;
  readonly region: string;
  readonly binary: string;
  readonly probe: string;
  readonly cores: string;
  readonly dataDir: string;
  readonly workDir: string;
  readonly env: Readonly<Record<string, string>>;
};

const scrubbed = ["TS_", "AWS_", "STRIPE_", "BUCKET_NAME", "DOTNET_"];

const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

export async function freePorts(count: number): Promise<number[]> {
  const servers = await Promise.all(
    Array.from({ length: count }, () =>
      new Promise<net.Server>((resolve, reject) => {
        const server = net.createServer();
        server.once("error", reject);
        server.listen(0, "127.0.0.1", () => resolve(server));
      })),
  );
  const ports = servers.map((server) => (server.address() as net.AddressInfo).port);
  await Promise.all(servers.map((server) => new Promise<void>((resolve) => server.close(() => resolve()))));
  return ports;
}

export class ServerNode {
  readonly options: NodeOptions;
  readonly url: string;
  readonly #port: number;
  readonly #log: string[] = [];
  #child: ChildProcess | undefined;
  #probe: net.Socket | undefined;
  #exit: string | undefined;

  constructor(options: NodeOptions, port: number) {
    this.options = options;
    this.#port = port;
    this.url = `http://127.0.0.1:${port}`;
  }

  get pid(): number {
    return this.#child?.pid ?? -1;
  }

  async start(timeoutMs = 180_000): Promise<number> {
    const directory = fs.mkdtempSync("/tmp/ts-bench-probe-");
    try {
      return await this.#startWithProbe(path.join(directory, "probe.sock"), timeoutMs);
    } finally {
      fs.rmSync(directory, { recursive: true, force: true });
    }
  }

  async #startWithProbe(socket: string, timeoutMs: number): Promise<number> {
    const env: NodeJS.ProcessEnv = {};
    for (const [key, value] of Object.entries(process.env)) {
      if (key === "DOTNET_ROOT" || !scrubbed.some((prefix) => key.startsWith(prefix))) {
        env[key] = value;
      }
    }
    Object.assign(env, {
      TS_PORT: String(this.#port),
      TS_DATA_DIR: this.options.dataDir,
      TS_PUBLIC_URL: this.url,
      TS_LOCAL_DEV: "true",
      TS_REGION: this.options.region,
      TS_NODE: this.options.name,
      TS_AUTH_RATE_LIMIT_PER_MINUTE: "1000000",
      TS_LOGIN_EMAIL_RATE_LIMIT_PER_MINUTE: "1000000",
      TS_MAX_OBJECT_BYTES: "33554432",
      TS_TIERED_ENABLED: "true",
      TS_BENCH_PROBE_SOCKET: socket,
      DOTNET_STARTUP_HOOKS: this.options.probe,
      DOTNET_NOLOGO: "1",
      ...this.options.env,
    });
    this.#exit = undefined;
    const started = performance.now();
    const child = spawn("taskset", ["-c", this.options.cores, this.options.binary], {
      cwd: this.options.workDir,
      env,
      stdio: ["ignore", "pipe", "pipe"],
    });
    const keep = (chunk: Buffer): void => {
      this.#log.push(chunk.toString("utf8"));
      if (this.#log.length > 200) {
        this.#log.shift();
      }
    };
    child.stdout?.on("data", keep);
    child.stderr?.on("data", keep);
    child.once("exit", (code, signal) => {
      this.#exit = `exited with ${String(code ?? signal)}`;
    });
    this.#child = child;
    for (;;) {
      if (this.#exit !== undefined || performance.now() - started > timeoutMs) {
        throw new Error(`${this.options.name} ${this.#exit ?? "is not ready"}\n${this.log()}`);
      }
      const ready = await fetch(`${this.url}/ready`, { signal: AbortSignal.timeout(2_000) })
        .then(async (response) => {
          await response.arrayBuffer();
          return response.status === 200;
        })
        .catch(() => false);
      if (ready) {
        break;
      }
      await delay(5);
    }
    const elapsed = performance.now() - started;
    this.#probe = net.connect(socket);
    await new Promise<void>((resolve, reject) => {
      this.#probe?.once("connect", () => resolve());
      this.#probe?.once("error", reject);
    });
    return elapsed;
  }

  log(): string {
    return this.#log.join("").split("\n").slice(-60).join("\n");
  }

  async snapshot(collect = false): Promise<Snapshot> {
    const probe = this.#probe;
    if (probe === undefined) {
      throw new Error(`${this.options.name} is not running`);
    }
    const text = await new Promise<string>((resolve, reject) => {
      let received = "";
      const onData = (chunk: Buffer): void => {
        received += chunk.toString("utf8");
        if (received.endsWith("\n")) {
          probe.off("data", onData);
          probe.off("error", reject);
          resolve(received);
        }
      };
      probe.on("data", onData);
      probe.once("error", reject);
      probe.write(collect ? "c" : "s");
    });
    const written = /^write_bytes: (\d+)$/m.exec(fs.readFileSync(`/proc/${this.pid}/io`, "utf8"))?.[1];
    return { ...(JSON.parse(text) as Omit<Snapshot, "writtenBytes">), writtenBytes: Number(written ?? 0) };
  }

  residentBytes(): number {
    const match = /^VmRSS:\s+(\d+) kB$/m.exec(fs.readFileSync(`/proc/${this.pid}/status`, "utf8"));
    return Number(match?.[1] ?? 0) * 1024;
  }

  async stop(): Promise<void> {
    const child = this.#child;
    this.#probe?.destroy();
    this.#probe = undefined;
    this.#child = undefined;
    if (child === undefined || this.#exit !== undefined) {
      return;
    }
    const exited = new Promise<void>((resolve) => child.once("exit", () => resolve()));
    child.kill("SIGTERM");
    const timer = setTimeout(() => child.kill("SIGKILL"), 30_000);
    await exited;
    clearTimeout(timer);
  }
}
