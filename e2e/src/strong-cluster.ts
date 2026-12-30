import type { ChildProcess } from "node:child_process";
import { randomBytes } from "node:crypto";
import fs from "node:fs";
import net from "node:net";
import os from "node:os";
import path from "node:path";
import { str } from "./assert.ts";
import { ClusterNode } from "./cluster.ts";
import { signInByMail } from "./functions.ts";
import { expectJson, HttpClient } from "./http.ts";
import { type BrokerSpec, delay, spawnBroker, stopProcess, TcpForwarder, waitFor, waitNatsQuorum } from "./phases/queue-owner.ts";
import { containerAllowlistFile, containerLedgerFile, PLATFORM_OWNER_EMAIL, reservePorts, resolveDotnetRoot, resolveServerBinary, serverLimits, startLimitMs } from "./server.ts";
import { createTenant, type Tenant } from "./tenant.ts";

export type StrongCluster = {
  readonly nodes: readonly ClusterNode[];
  readonly clients: readonly HttpClient[];
  readonly tenant: Tenant;
  readonly move: (database: string, toNode: string) => Promise<number>;
  readonly ownerOf: (database: string, region?: string) => Promise<string>;
  readonly loseBrokerReply: (substring: string) => void;
  readonly losePushes: (share: number) => void;
  readonly stop: () => Promise<void>;
};

export type LinkDelay = (from: string, to: string) => number;

function delayedLink(targetPort: number, oneWayMs: number, lose: () => boolean): Promise<net.Server> {
  const relay = (from: net.Socket, to: net.Socket): void => {
    from.on("data", (chunk: Buffer) => {
      if (chunk.subarray(0, 32).includes("POST /internal/replication/push") && lose()) {
        from.destroy();
        to.destroy();
        return;
      }
      setTimeout(() => to.write(chunk), oneWayMs);
    });
    from.on("close", () => setTimeout(() => to.destroy(), oneWayMs));
    from.on("error", () => to.destroy());
  };
  const server = net.createServer({ noDelay: true }, (client) => {
    const upstream = net.connect({ port: targetPort, host: "127.0.0.1", noDelay: true });
    relay(client, upstream);
    relay(upstream, client);
  });
  return new Promise((resolve) => server.listen(0, "127.0.0.1", () => resolve(server)));
}

export async function startStrongCluster(regions: readonly string[], linkDelay?: LinkDelay, extra: Readonly<Record<string, string>> = {}): Promise<StrongCluster> {
  const root = fs.mkdtempSync(path.join(process.env["TS_STRONG_ROOT"] ?? os.tmpdir(), "terrascale-strong-"));
  const reservation = await reservePorts(9 + regions.length * 3);
  const p = reservation.ports;
  const brokerSpecs: BrokerSpec[] = [0, 1, 2].map((i) => ({
    name: `n${i + 1}`, client: p[i * 3]!, proxy: 0, route: p[i * 3 + 1]!, http: p[i * 3 + 2]!, conf: path.join(root, `nats-n${i + 1}.conf`),
  }));
  for (const s of brokerSpecs) {
    const dir = path.join(root, `nats-${s.name}`);
    fs.mkdirSync(dir, { recursive: true });
    const routes = brokerSpecs.filter((o) => o.route !== s.route).map((o) => `    "nats-route://127.0.0.1:${o.route}"`).join("\n");
    fs.writeFileSync(s.conf, [
      `server_name: ${s.name}`, "host: 127.0.0.1", `port: ${s.client}`, `http: 127.0.0.1:${s.http}`,
      `jetstream { store_dir: "${dir}" }`,
      `cluster { name: ts_strong, listen: 127.0.0.1:${s.route}, no_advertise: true, routes [`, routes, "] }",
    ].join("\n"));
  }
  const specs = regions.map((region, i) => ({
    name: `${region}-${regions.slice(0, i + 1).filter((r) => r === region).length}`,
    region, port: p[9 + i * 3]!, internalPort: p[10 + i * 3]!, natsPort: p[11 + i * 3]!,
  }));
  const forwarders = specs.map((s, i) => new TcpForwarder(s.natsPort, brokerSpecs[i % 3]!.client));
  const brokers: ChildProcess[] = [];
  const links: net.Server[] = [];
  let lostPushes = 0;
  const nodes: ClusterNode[] = [];
  const stop = async (): Promise<void> => {
    for (const n of nodes) if (n.pid !== undefined) process.kill(n.pid, "SIGCONT");
    await Promise.all(nodes.map((n) => n.stop()));
    await Promise.all(forwarders.map((f) => f.stop()));
    await Promise.all(brokers.map((b) => stopProcess(b)));
    for (const link of links) link.close();
    if (process.env["TS_STRONG_KEEP"] === undefined) fs.rmSync(root, { recursive: true, force: true });
  };
  try {
    for (const s of brokerSpecs) brokers.push(spawnBroker(s));
    for (const f of forwarders) await f.start();
    await waitNatsQuorum(brokerSpecs);
    const secrets = path.join(root, "secrets");
    fs.mkdirSync(secrets, { recursive: true });
    const secret = (name: string): string => {
      const file = path.join(secrets, name);
      fs.writeFileSync(file, `${name}-${randomBytes(24).toString("hex")}\n`, { mode: 0o600 });
      return file;
    };
    const peersFileFor = async (self: (typeof specs)[number]): Promise<string> => {
      const file = path.join(root, `peers-${self.name}.json`);
      const peers = await Promise.all(specs.map(async (s) => {
        const oneWay = s === self ? 0 : linkDelay?.(self.region, s.region) ?? 0;
        if (oneWay === 0) return { nodeId: s.name, region: s.region, host: "127.0.0.1", internalHttpPort: s.internalPort };
        const link = await delayedLink(s.internalPort, oneWay, () => Math.random() < lostPushes);
        links.push(link);
        return { nodeId: s.name, region: s.region, host: "127.0.0.1", internalHttpPort: (link.address() as net.AddressInfo).port };
      }));
      fs.writeFileSync(file, JSON.stringify(peers));
      return file;
    };
    const mailDir = path.join(root, "mail");
    fs.mkdirSync(mailDir, { recursive: true });
    const shared = {
      TS_STRIPE_WEBHOOK_SECRET: serverLimits.stripeWebhookSecret,
      TS_STRIPE_PRICE_PRO: serverLimits.stripeProPriceId,
      TS_MASTER_KEY_FILE: secret("master"),
      TS_PEER_SECRET_FILE: secret("peer"),
      TS_REPLICATION_INTERVAL_MS: "250",
      TS_INTERNAL_BIND: "127.0.0.1",
      TS_OIDC_ISSUER: "http://strong-cluster.test",
      TS_PLATFORM_OWNER_EMAIL: PLATFORM_OWNER_EMAIL,
      TS_SMTP_CAPTURE_DIR: mailDir,
      TS_AUTH_RATE_LIMIT_PER_MINUTE: "6000",
      TS_NATS_REPLICAS: "3",
      TS_PLATFORM_SPLIT: "true",
      TS_TENANCY_AUTHORITY_NODE: specs[0]!.name,
      TS_CONTAINERS_AUTHORITY_NODE: specs[0]!.name,
      ...extra,
    };
    for (const s of specs) {
      const dataDir = path.join(root, `${s.name}-data`);
      fs.mkdirSync(dataDir, { recursive: true });
      const node = new ClusterNode(resolveServerBinary(), resolveDotnetRoot(), {
        name: s.name, region: s.region, port: s.port, internalPort: s.internalPort, dataDir,
        env: {
          ...shared,
          TS_INTERNAL_PORT: String(s.internalPort),
          TS_PEERS_FILE: await peersFileFor(s),
          TS_NATS_URL: `nats://127.0.0.1:${s.natsPort}`,
          TS_CONTAINERS_ALLOWLIST: containerAllowlistFile(dataDir),
          TS_CONTAINERS_LEDGER: containerLedgerFile(dataDir),
        },
      });
      nodes.push(node);
      node.start();
    }
    await Promise.all(nodes.map((n) => n.waitReady(startLimitMs)));
    const clients = nodes.map((n) => new HttpClient(n.url));
    const tenant = await createTenant(clients[0]!, "strong", "plain", true);
    const platform = await signInByMail(clients[0]!, mailDir, PLATFORM_OWNER_EMAIL);
    await waitFor("platform session on every server", 10_000, async () => {
      for (const c of clients) expectJson(await c.get("/databases/plain", { token: tenant.key }), 200, "plain visible");
    });
    const move = async (database: string, toNode: string): Promise<number> => {
      for (const [i, client] of clients.entries()) {
        if (nodes[i]!.pid === undefined) continue;
        const moved = await client.post("/platform/strong-owners/move", { projectId: tenant.projectId, database, toNode }, { token: platform.token, timeoutMs: 60_000 }).catch(() => undefined);
        if (moved !== undefined && moved.status !== 401 && moved.status !== 403) return moved.status;
      }
      return 0;
    };
    const ownerOf = (database: string, region?: string): Promise<string> => waitFor(`owner of ${database}`, 30_000, async () => {
      for (const [i, node] of nodes.entries()) {
        if (node.pid === undefined || (region !== undefined && node.spec.region !== region)) continue;
        const res = await clients[i]!.get(`/databases/${database}/collections`, { token: tenant.key, headers: { "X-TerraScale-Strong-Hop": "1" }, timeoutMs: 1_500 }).catch(() => undefined);
        if (res?.status === 200) return node.spec.name;
      }
      throw new Error("no server serves it");
    });
    return { nodes, clients, tenant, move, ownerOf, losePushes: (share) => { lostPushes = share; }, loseBrokerReply: (substring) => { for (const f of forwarders) f.armDropReplyOnce(substring, () => { for (const o of forwarders) o.clearDrop(); }); }, stop };
  } catch (error) {
    const dump = nodes.map((n) => n.logs.dump()).join("\n").slice(-6000);
    await stop();
    throw new Error(`${error instanceof Error ? error.message : String(error)}\n${dump}`);
  }
}

export { delay, str, waitFor };
