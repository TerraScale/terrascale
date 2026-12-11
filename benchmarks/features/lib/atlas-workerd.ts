import { spawn, spawnSync, type ChildProcess } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { LogBuffer, reservePorts } from "../../../e2e/src/server.ts";
import type { RegionNodeInfo } from "./cluster.ts";

export type AtlasTopologyDoc = {
  readonly updated: number;
  readonly regions: readonly {
    readonly id: string;
    readonly name: string;
    readonly country: string;
    readonly lat: number;
    readonly lon: number;
    readonly url: string;
    readonly ok: boolean;
  }[];
  readonly services: readonly {
    readonly id: string;
    readonly name: string;
    readonly url: string;
    readonly health?: string;
  }[];
};

export type AtlasPlacementDoc = {
  readonly project: string;
  readonly database: string;
  readonly region: string | null;
  readonly updated: number;
};

type KeyBundle = {
  readonly privateKey: CryptoKey;
  readonly publicJwk: JsonWebKey;
  readonly privateJwk: JsonWebKey;
};

function b64url(bytes: Uint8Array): string {
  return Buffer.from(bytes).toString("base64url");
}

async function generateEs256(): Promise<KeyBundle> {
  const pair = await crypto.subtle.generateKey({ name: "ECDSA", namedCurve: "P-256" }, true, ["sign", "verify"]);
  const privateJwk = (await crypto.subtle.exportKey("jwk", pair.privateKey)) as JsonWebKey;
  const publicJwk = (await crypto.subtle.exportKey("jwk", pair.publicKey)) as JsonWebKey;
  delete publicJwk.key_ops;
  delete publicJwk.ext;
  delete privateJwk.key_ops;
  delete privateJwk.ext;
  return { privateKey: pair.privateKey, publicJwk, privateJwk };
}

function findExecutable(candidates: readonly string[], label: string): string {
  for (const candidate of candidates) {
    if (candidate.length > 0 && fs.existsSync(candidate)) {
      return candidate;
    }
  }
  const which = spawnSync("which", [label], { encoding: "utf8" });
  if (which.status === 0) {
    const resolved = (which.stdout ?? "").trim().split("\n")[0] ?? "";
    if (resolved.length > 0) {
      return resolved;
    }
  }
  throw new Error(`${label} binary not found (checked ${candidates.join(", ")} and PATH)`);
}

const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

export class WorkerdAtlas {
  readonly workDir: string;
  readonly port: number;
  readonly baseUrl: string;
  readonly atlasUrl: string;
  readonly edgeUrl: string;
  readonly workerdBin: string;
  readonly workerdVersion: string;
  readonly logs = new LogBuffer(400);
  readonly #publishKey: KeyBundle;
  #child: ChildProcess | undefined;
  #exited: Promise<void> = Promise.resolve();
  #stopped = false;

  private constructor(
    workDir: string,
    port: number,
    workerdBin: string,
    workerdVersion: string,
    publishKey: KeyBundle,
  ) {
    this.workDir = workDir;
    this.port = port;
    this.baseUrl = `http://127.0.0.1:${port}`;
    this.atlasUrl = `${this.baseUrl}/atlas`;
    this.edgeUrl = `${this.baseUrl}/edge`;
    this.workerdBin = workerdBin;
    this.workerdVersion = workerdVersion;
    this.#publishKey = publishKey;
  }

  static async create(workerDir: string): Promise<WorkerdAtlas> {
    const entry = path.join(workerDir, "src", "index.ts");
    if (!fs.existsSync(entry)) {
      throw new Error(`worker entry missing at ${entry}`);
    }
    const workerdBin = findExecutable(
      [
        process.env["TS_WORKERD_BIN"] ?? "",
        path.join(workerDir, "node_modules", ".bin", "workerd"),
      ],
      "workerd",
    );
    const esbuildBin = findExecutable(
      [
        process.env["TS_ESBUILD_BIN"] ?? "",
        path.join(workerDir, "node_modules", ".bin", "esbuild"),
      ],
      "esbuild",
    );
    const versionOut = spawnSync(workerdBin, ["--version"], { encoding: "utf8" });
    const workerdVersion = (versionOut.stdout ?? "").trim().split("\n")[0] ?? "unknown";

    const workDir = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-workerd-atlas-"));
    try {
      return await WorkerdAtlas.#configure(workDir, workerDir, entry, esbuildBin, workerdBin, workerdVersion);
    } catch (error) {
      fs.rmSync(workDir, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
      throw error;
    }
  }

  static async #configure(
    workDir: string,
    workerDir: string,
    entry: string,
    esbuildBin: string,
    workerdBin: string,
    workerdVersion: string,
  ): Promise<WorkerdAtlas> {
    const bundlePath = path.join(workDir, "worker.mjs");
    const bundled = spawnSync(
      esbuildBin,
      [
        entry,
        "--bundle",
        "--format=esm",
        "--target=es2022",
        "--external:cloudflare:workers",
        "--external:node:*",
        "--loader:.html=text",
        "--loader:.sh=text",
        `--outfile=${bundlePath}`,
      ],
      { cwd: workerDir, encoding: "utf8" },
    );
    if (bundled.status !== 0) {
      throw new Error(`esbuild worker bundle failed: ${bundled.stderr || bundled.stdout}`);
    }

    const pinKey = await generateEs256();
    const publishKey = await generateEs256();
    const publishJwks = JSON.stringify({ keys: [publishKey.publicJwk] });
    const reserved = await reservePorts(1);
    const [port] = reserved.ports;
    await reserved.release();
    if (port === undefined) {
      throw new Error("failed to allocate TCP port for workerd");
    }
    const doDir = path.join(workDir, "do");
    const kvDir = path.join(workDir, "kv");
    fs.mkdirSync(doDir, { recursive: true });
    fs.mkdirSync(kvDir, { recursive: true });

    const capnpText = (value: string): string => JSON.stringify(value);
    const capnp = [
      'using Workerd = import "/workerd/workerd.capnp";',
      "",
      "const config :Workerd.Config = (",
      "  services = [",
      '    (name = "internet", network = (allow = ["public", "private", "local"])),',
      `    (name = "do-storage", disk = (path = ${capnpText(doDir)}, writable = true)),`,
      `    (name = "kv-storage", disk = (path = ${capnpText(kvDir)}, writable = true)),`,
      '    (name = "ts-orch", worker = (',
      '      modules = [(name = "worker.mjs", esModule = embed "worker.mjs")],',
      '      compatibilityDate = "2026-09-13",',
      '      compatibilityFlags = ["nodejs_als"],',
      '      globalOutbound = "internet",',
      '      durableObjectStorage = (localDisk = "do-storage"),',
      "      durableObjectNamespaces = [",
      '        (className = "FleetDO", uniqueKey = "fleet-do", enableSql = true),',
      '        (className = "Atlas", uniqueKey = "atlas-do", enableSql = true),',
      "      ],",
      "      bindings = [",
      '        (name = "FLEET_DO", durableObjectNamespace = "FleetDO"),',
      '        (name = "ATLAS", durableObjectNamespace = "Atlas"),',
      '        (name = "ATLAS_KV", kvNamespace = "kv-storage"),',
      '        (name = "FLEET_DO_LOCATION_HINT", text = "sam"),',
      '        (name = "ORCH_HOST", text = "orch.terrascale.tech"),',
      '        (name = "ATLAS_HOST", text = "atlas.terrascale.tech"),',
      '        (name = "APP_HOSTS", text = "terrascale.tech,www.terrascale.tech"),',
      '        (name = "LOCAL_DEV", text = "true"),',
      '        (name = "DEV_ORIGINS", text = "1"),',
      `        (name = "PIN_SIGNING_KEY", text = ${capnpText(JSON.stringify(pinKey.privateJwk))}),`,
      `        (name = "TOPOLOGY_PUBLISH_KEYS", text = ${capnpText(publishJwks)}),`,
      `        (name = "PLACEMENT_PUBLISH_KEYS", text = ${capnpText(publishJwks)}),`,
      "      ],",
      "    )),",
      "  ],",
      "  sockets = [",
      `    (name = "http", address = "127.0.0.1:${port}", http = (), service = "ts-orch"),`,
      "  ],",
      ");",
      "",
    ].join("\n");
    fs.writeFileSync(path.join(workDir, "config.capnp"), capnp);

    return new WorkerdAtlas(workDir, port, workerdBin, workerdVersion, publishKey);
  }

  async start(timeoutMs = 20_000): Promise<void> {
    const child = spawn(
      this.workerdBin,
      ["serve", "--experimental", path.join(this.workDir, "config.capnp")],
      { cwd: this.workDir, stdio: ["ignore", "pipe", "pipe"] },
    );
    this.#exited = new Promise<void>((resolve) => {
      child.once("exit", () => resolve());
      child.once("error", () => resolve());
    });
    child.stdout?.on("data", (chunk: Buffer) => this.logs.push("workerd out", chunk));
    child.stderr?.on("data", (chunk: Buffer) => this.logs.push("workerd err", chunk));
    this.#child = child;

    const deadline = Date.now() + timeoutMs;
    let last = "no response";
    while (Date.now() < deadline) {
      if (child.exitCode !== null) {
        throw new Error(`workerd exited early with code ${child.exitCode}\n${this.logs.dump()}`);
      }
      try {
        const res = await fetch(`${this.atlasUrl}/health`, { signal: AbortSignal.timeout(1_000) });
        if (res.status === 200) {
          return;
        }
        last = `status ${res.status}`;
      } catch (error) {
        last = error instanceof Error ? error.message : String(error);
      }
      await delay(100);
    }
    throw new Error(`workerd Atlas not ready after ${timeoutMs}ms (${last})\n${this.logs.dump()}`);
  }

  async signPublish(bodyText: string, timestamp: string): Promise<string> {
    const bodyBytes = new TextEncoder().encode(bodyText);
    const prefix = new TextEncoder().encode(`atlas-publish\n${timestamp}\n`);
    const signedInput = new Uint8Array(prefix.length + bodyBytes.length);
    signedInput.set(prefix, 0);
    signedInput.set(bodyBytes, prefix.length);
    const sigRaw = await crypto.subtle.sign({ name: "ECDSA", hash: "SHA-256" }, this.#publishKey.privateKey, signedInput);
    return b64url(new Uint8Array(sigRaw));
  }

  async publishRaw(bodyText: string, timestamp: string, signature: string): Promise<{ status: number; text: string }> {
    const res = await fetch(`${this.atlasUrl}/publish`, {
      method: "POST",
      headers: {
        "Content-Type": "application/json",
        "X-Atlas-Timestamp": timestamp,
        "X-Atlas-Signature": signature,
      },
      body: bodyText,
      signal: AbortSignal.timeout(10_000),
    });
    return { status: res.status, text: await res.text() };
  }

  async publish(payload: { topology?: AtlasTopologyDoc; placements?: readonly AtlasPlacementDoc[] }): Promise<Record<string, unknown>> {
    const bodyText = JSON.stringify(payload);
    const ts = String(Math.floor(Date.now() / 1000));
    const res = await this.publishRaw(bodyText, ts, await this.signPublish(bodyText, ts));
    if (res.status !== 200) {
      throw new Error(`POST /atlas/publish -> ${res.status}: ${res.text.slice(0, 400)}`);
    }
    const parsed: unknown = JSON.parse(res.text);
    if (typeof parsed !== "object" || parsed === null || Array.isArray(parsed)) {
      throw new Error(`POST /atlas/publish returned a non-object body: ${res.text.slice(0, 200)}`);
    }
    return parsed as Record<string, unknown>;
  }

  buildTopology(gru: RegionNodeInfo, fra: RegionNodeInfo, updated = Math.floor(Date.now() / 1000)): AtlasTopologyDoc {
    return {
      updated,
      regions: [
        { id: "gru", name: "Sao Paulo", country: "BR", lat: gru.lat, lon: gru.lon, url: gru.url, ok: true },
        { id: "fra", name: "Frankfurt", country: "DE", lat: fra.lat, lon: fra.lon, url: fra.url, ok: true },
      ],
      services: [
        { id: "terrascale", name: "TerraScale", url: gru.url, health: `${gru.url}/ready` },
        { id: "docs", name: "Docs", url: gru.url, health: `${gru.url}/health` },
      ],
    };
  }

  async stop(): Promise<void> {
    if (this.#stopped) {
      return;
    }
    this.#stopped = true;
    const child = this.#child;
    try {
      if (child !== undefined && child.exitCode === null && child.signalCode === null) {
        const exited = this.#exited;
        child.kill("SIGTERM");
        const graceful = await Promise.race([exited.then(() => true), delay(4_000).then(() => false)]);
        if (!graceful) {
          child.kill("SIGKILL");
          await Promise.race([exited, delay(10_000)]);
        }
      }
    } finally {
      fs.rmSync(this.workDir, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
    }
  }
}
