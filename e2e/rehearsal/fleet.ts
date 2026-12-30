import { spawn, spawnSync, type ChildProcess } from "node:child_process";
import { randomBytes } from "node:crypto";
import fs from "node:fs";
import path from "node:path";
import { createInterface } from "node:readline";
import { ClusterNode } from "../src/cluster.ts";
import { HttpClient } from "../src/http.ts";
import { waitNatsQuorum, type BrokerSpec } from "../src/phases/queue-owner.ts";
import { containerAllowlistFile, containerLedgerFile, PLATFORM_OWNER_EMAIL, reservePorts, resolveDotnetRoot, resolveServerBinary, serverLimits } from "../src/server.ts";

export const memoryLimit = process.env["TS_REHEARSAL_MEMORY"] ?? "2048M";
const limited = spawnSync("systemd-run", ["--user", "--scope", "--quiet", "true"], { stdio: "ignore" }).status === 0;
const processors = process.env["TS_REHEARSAL_CPU"];
export const work = path.resolve(process.env["TS_REHEARSAL_ROOT"] ?? path.join(import.meta.dirname, "../../.cache/rehearsal"));
export const snapshotDir = path.join(work, "snapshot");
export const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));
export const regionOf = (name: string): string => name.split("-")[0] ?? name;

const oneWayMs: Readonly<Record<string, number>> = { "fra-gru": 100, "gru-sjc": 90, "fra-sjc": 75 };
const linkDelay = (a: string, b: string): number => (a === b ? 0 : oneWayMs[[a, b].sort().join("-")] ?? 80);

export function preflight(): void {
  const nats = process.env["TS_NATS_BIN"] ?? "nats-server";
  if (spawnSync(nats, ["--version"], { stdio: "ignore" }).status !== 0) throw new Error("nats-server was not found; set TS_NATS_BIN to it");
  fs.mkdirSync(work, { recursive: true });
  const space = fs.statfsSync(work);
  const free = (space.bavail * space.bsize) / 1024 ** 3;
  if (free < 15) throw new Error(`${work} has ${free.toFixed(0)} GB left and the rehearsal needs 15; set TS_REHEARSAL_ROOT to another folder`);
  if (!limited) console.log("systemd-run does not work here, so the servers run without a memory limit");
}

export async function until<T>(label: string, ms: number, probe: () => Promise<T> | T, every = 150): Promise<T> {
  const end = Date.now() + ms;
  let last = "no attempt";
  while (Date.now() < end) {
    try {
      return await probe();
    } catch (error) {
      last = error instanceof Error ? error.message : String(error);
    }
    await delay(every);
  }
  throw new Error(`${label}: not within ${ms} ms (${last})`);
}

export const copyTree = async (from: string, to: string): Promise<void> => {
  fs.mkdirSync(path.dirname(to), { recursive: true });
  await new Promise<void>((resolve, reject) => {
    spawn("cp", ["-a", "--reflink=auto", from, to], { stdio: "inherit" }).once("exit", (code) => (code === 0 ? resolve() : reject(new Error(`cp ${from} ended with ${code}`))));
  });
};

type Member = { readonly node: ClusterNode; readonly http: HttpClient; readonly internal: HttpClient; readonly port: number; readonly internalPort: number; readonly peersFile: string };

export class Fleet {
  readonly dir: string;
  readonly members = new Map<string, Member>();
  readonly #brokers: ChildProcess[] = [];
  readonly #links = new Map<string, number>();
  readonly #waiting = new Map<string, (port: number) => void>();
  #relay: ChildProcess | undefined;
  readonly #secrets: { readonly master: string; readonly peer: string };
  #natsUrls: Record<string, string> = {};
  #listed: string[] = [];

  constructor(dir: string) {
    this.dir = dir;
    fs.mkdirSync(dir, { recursive: true });
    const file = path.join(dir, "secrets.json");
    if (!fs.existsSync(file)) fs.writeFileSync(file, JSON.stringify({ master: randomBytes(24).toString("hex"), peer: randomBytes(24).toString("hex") }), { mode: 0o600 });
    this.#secrets = JSON.parse(fs.readFileSync(file, "utf8")) as { master: string; peer: string };
    for (const name of ["mail", "s3"]) fs.mkdirSync(path.join(dir, name), { recursive: true });
  }

  get mail(): string { return path.join(this.dir, "mail"); }
  data(name: string): string { return path.join(this.dir, name); }
  http(name: string): HttpClient { return this.of(name).http; }
  node(name: string): ClusterNode { return this.of(name).node; }
  of(name: string): Member {
    const found = this.members.get(name);
    if (found === undefined) throw new Error(`no server ${name}`);
    return found;
  }

  agent(name: string): Record<string, string> {
    return { "x-terrascale-peer-secret": this.#secrets.peer, "x-terrascale-peer-node": name };
  }

  async brokers(): Promise<void> {
    const { ports } = await reservePorts(9);
    const specs: BrokerSpec[] = [0, 1, 2].map((i) => ({ name: `n${i + 1}`, client: ports[i * 3] ?? 0, proxy: 0, route: ports[i * 3 + 1] ?? 0, http: ports[i * 3 + 2] ?? 0, conf: path.join(this.dir, `nats-n${i + 1}.conf`) }));
    for (const s of specs) {
      const store = path.join(this.dir, `nats-${s.name}`);
      fs.mkdirSync(store, { recursive: true });
      const routes = specs.filter((o) => o !== s).map((o) => `"nats-route://127.0.0.1:${o.route}"`).join("\n");
      fs.writeFileSync(s.conf, `server_name: ${s.name}\nhost: 127.0.0.1\nport: ${s.client}\nhttp: 127.0.0.1:${s.http}\njetstream { store_dir: "${store}" }\ncluster { name: ts_rehearsal, listen: 127.0.0.1:${s.route}, no_advertise: true, routes [\n${routes}\n] }\n`);
      this.#brokers.push(spawn(process.env["TS_NATS_BIN"] ?? "nats-server", ["-c", s.conf], { stdio: "ignore" }));
    }
    await waitNatsQuorum(specs).catch(() => waitNatsQuorum(specs)).catch(() => waitNatsQuorum(specs));
    this.#natsUrls = Object.fromEntries(["gru", "fra", "sjc"].map((region, i) => [region, `nats://127.0.0.1:${specs[i]?.client ?? 0}`]));
  }

  #link(key: string, target: number, ms: number): Promise<number> {
    if (this.#relay === undefined) {
      this.#relay = spawn(process.execPath, [path.join(import.meta.dirname, "links.ts")], { stdio: ["pipe", "pipe", "inherit"] });
      createInterface({ input: this.#relay.stdout! }).on("line", (line) => {
        const made = JSON.parse(line) as { key: string; port: number };
        this.#waiting.get(made.key)?.(made.port);
      });
    }
    return new Promise((resolve) => {
      this.#waiting.set(key, resolve);
      this.#relay?.stdin?.write(`${JSON.stringify({ key, target, ms })}\n`);
    });
  }

  async define(name: string, extra: Readonly<Record<string, string>> = {}): Promise<void> {
    const { ports } = await reservePorts(2);
    const [port, internalPort] = [ports[0] ?? 0, ports[1] ?? 0];
    const dataDir = this.data(name);
    fs.mkdirSync(dataDir, { recursive: true });
    const peersFile = path.join(this.dir, `peers-${name}.json`);
    fs.writeFileSync(peersFile, "[]");
    if (!fs.existsSync(containerAllowlistFile(dataDir))) fs.writeFileSync(containerAllowlistFile(dataDir), JSON.stringify({ services: [] }));
    const node = new ClusterNode(resolveServerBinary(), resolveDotnetRoot(), {
      name, region: regionOf(name), port, internalPort, dataDir,
      env: {
        TS_MASTER_KEY: this.#secrets.master, TS_PEER_SECRET: this.#secrets.peer, TS_INTERNAL_BIND: "127.0.0.1", TS_INTERNAL_PORT: String(internalPort), TS_PEERS_FILE: peersFile,
        TS_OIDC_ISSUER: "http://rehearsal.test", TS_PLATFORM_OWNER_EMAIL: PLATFORM_OWNER_EMAIL, TS_SMTP_CAPTURE_DIR: this.mail, TS_AUTH_RATE_LIMIT_PER_MINUTE: "60000",
        TS_NATS_REPLICAS: "3", TS_NATS_URL: JSON.stringify(this.#natsUrls), TS_PLATFORM_SPLIT: "true", TS_TENANCY_AUTHORITY_NODE: "gru-1", TS_CONTAINERS_AUTHORITY_NODE: "gru-1",
        TS_CONTAINERS_ALLOWLIST: containerAllowlistFile(dataDir), TS_CONTAINERS_LEDGER: containerLedgerFile(dataDir), TS_APPS_DOMAIN: "localhost", TS_WEBHOOKS_ALLOW_LOOPBACK: "true",
        TS_STRIPE_WEBHOOK_SECRET: serverLimits.stripeWebhookSecret, TS_STRIPE_PRICE_PRO: serverLimits.stripeProPriceId, TS_STRIPE_PRICE_ENTERPRISE: serverLimits.stripeEnterprisePriceId,
        TS_S3_LOCAL_DIR: path.join(this.dir, "s3"), TS_TIERED_ENABLED: "true", TS_TIERED_BLOB_ENABLED: "true", ...extra,
      },
    });
    this.members.set(name, { node, http: new HttpClient(node.url), internal: new HttpClient(node.internalUrl ?? ""), port, internalPort, peersFile });
  }

  async list(names: readonly string[]): Promise<void> {
    this.#listed = [...names];
    for (const [self, member] of this.members) {
      const peers = await Promise.all(names.map(async (name) => {
        const target = this.of(name).internalPort;
        const ms = linkDelay(regionOf(self), regionOf(name));
        if (ms === 0) return { nodeId: name, region: regionOf(name), host: "127.0.0.1", internalHttpPort: target };
        const key = `${self}>${name}`;
        if (!this.#links.has(key)) {
          this.#links.set(key, await this.#link(key, target, ms));
        }
        return { nodeId: name, region: regionOf(name), host: "127.0.0.1", internalHttpPort: this.#links.get(key) };
      }));
      fs.writeFileSync(`${member.peersFile}.new`, JSON.stringify(peers));
      fs.renameSync(`${member.peersFile}.new`, member.peersFile);
    }
  }

  get listed(): readonly string[] { return this.#listed; }

  start(name: string): void {
    if (!limited) return this.node(name).start();
    this.node(name).start(["systemd-run", "--user", "--scope", "--quiet", "-p", `MemoryMax=${memoryLimit}`, "-p", "MemorySwapMax=0", ...(processors === undefined ? [] : ["-p", `CPUQuota=${processors}`])]);
  }

  async stopNode(name: string, limit = 40_000): Promise<number> {
    const node = this.node(name);
    const begun = performance.now();
    process.kill(node.pid ?? 0, "SIGTERM");
    if ((await node.waitExit(limit)) === undefined) throw new Error(`${name} did not stop`);
    return performance.now() - begun;
  }

  async close(): Promise<void> {
    await Promise.all([...this.members.values()].map(({ node }) => node.stop()));
    for (const broker of this.#brokers) broker.kill("SIGTERM");
    await delay(700);
    for (const broker of this.#brokers) broker.kill("SIGKILL");
    this.#relay?.kill("SIGKILL");
  }
}
