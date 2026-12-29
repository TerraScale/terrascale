import { spawn, type ChildProcess } from "node:child_process";
import { LogBuffer } from "./server.ts";

export type NodeSpec = {
  readonly name: string;
  readonly region: string;
  readonly port: number;
  readonly internalPort: number | undefined;
  readonly dataDir: string;
  readonly env: Readonly<Record<string, string>>;
};

export type ExitResult = {
  readonly code: number | null;
  readonly signal: NodeJS.Signals | null;
};

const scrubbedPrefixes = ["TS_", "AWS_", "STRIPE_", "BUCKET_NAME", "SENTRY_"];

const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

export class ClusterNode {
  readonly spec: NodeSpec;
  readonly url: string;
  readonly internalUrl: string | undefined;
  readonly logs = new LogBuffer(600);
  readonly #binary: string;
  readonly #dotnetRoot: string | undefined;
  #child: ChildProcess | undefined;
  #exit: Promise<ExitResult> | undefined;
  #exited: ExitResult | undefined;

  constructor(binary: string, dotnetRoot: string | undefined, spec: NodeSpec) {
    this.#binary = binary;
    this.#dotnetRoot = dotnetRoot;
    this.spec = spec;
    this.url = `http://127.0.0.1:${spec.port}`;
    this.internalUrl = spec.internalPort === undefined ? undefined : `http://127.0.0.1:${spec.internalPort}`;
  }

  get pid(): number | undefined {
    return this.#exited === undefined ? this.#child?.pid : undefined;
  }

  get exited(): ExitResult | undefined {
    return this.#exited;
  }

  start(launcher?: readonly [string, ...string[]]): void {
    const env: NodeJS.ProcessEnv = {};
    for (const [key, value] of Object.entries(process.env)) {
      if (!scrubbedPrefixes.some((prefix) => key.startsWith(prefix))) {
        env[key] = value;
      }
    }
    Object.assign(env, {
      TS_PORT: String(this.spec.port),
      TS_DATA_DIR: this.spec.dataDir,
      TS_PUBLIC_URL: this.url,
      TS_LOCAL_DEV: "true",
      TS_REGION: this.spec.region,
      TS_NODE: this.spec.name,
      DOTNET_NOLOGO: "1",
      DOTNET_CLI_TELEMETRY_OPTOUT: "1",
      ...this.spec.env,
    });
    if (this.#dotnetRoot !== undefined) {
      env["DOTNET_ROOT"] = this.#dotnetRoot;
    }
    this.#exited = undefined;
    const child = spawn(launcher?.[0] ?? this.#binary, launcher ? [...launcher.slice(1), this.#binary] : [], {
      cwd: this.spec.dataDir,
      env,
      stdio: ["ignore", "pipe", "pipe"],
    });
    child.stdout?.on("data", (chunk: Buffer) => this.logs.push(`${this.spec.name} out`, chunk));
    child.stderr?.on("data", (chunk: Buffer) => this.logs.push(`${this.spec.name} err`, chunk));
    this.#exit = new Promise((resolve) => {
      child.once("exit", (code, signal) => {
        this.#exited = { code, signal };
        resolve(this.#exited);
      });
      child.once("error", () => {
        this.#exited = { code: -1, signal: null };
        resolve(this.#exited);
      });
    });
    this.#child = child;
  }

  async waitReady(timeoutMs: number): Promise<void> {
    const deadline = Date.now() + timeoutMs;
    let last = "no response yet";
    while (Date.now() < deadline) {
      if (this.#exited !== undefined) {
        throw new Error(`${this.spec.name} exited (code ${String(this.#exited.code)}) before /ready\n${this.logs.dump()}`);
      }
      try {
        const res = await fetch(`${this.url}/ready`, { signal: AbortSignal.timeout(1_000) });
        if (res.status === 200) {
          return;
        }
        last = `${res.status} ${(await res.text()).slice(0, 200)}`;
      } catch (error) {
        last = error instanceof Error ? error.message : String(error);
      }
      await delay(150);
    }
    throw new Error(`${this.spec.name} not ready after ${timeoutMs}ms (${last})\n${this.logs.dump()}`);
  }

  async waitExit(timeoutMs: number): Promise<ExitResult | undefined> {
    if (this.#exit === undefined) {
      return undefined;
    }
    let timer: ReturnType<typeof setTimeout> | undefined;
    const deadline = new Promise<undefined>((resolve) => {
      timer = setTimeout(() => resolve(undefined), timeoutMs);
    });
    try {
      return await Promise.race([this.#exit, deadline]);
    } finally {
      clearTimeout(timer);
    }
  }

  async kill(): Promise<ExitResult> {
    const pid = this.#child?.pid;
    if (pid === undefined || this.#exited !== undefined) {
      throw new Error(`${this.spec.name} is not running`);
    }
    process.kill(pid, "SIGKILL");
    const exited = await this.waitExit(5_000);
    if (exited === undefined) {
      throw new Error(`${this.spec.name} (pid ${pid}) did not exit within 5000ms of SIGKILL`);
    }
    return exited;
  }

  async stop(): Promise<void> {
    const child = this.#child;
    if (child === undefined || this.#exited !== undefined) {
      return;
    }
    child.kill("SIGTERM");
    if ((await this.waitExit(5_000)) === undefined) {
      child.kill("SIGKILL");
      await this.waitExit(5_000);
    }
  }
}
