import { randomBytes } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { ClusterNode } from "../../../e2e/src/cluster.ts";
import { reservePorts, resolveDotnetRoot, resolveServerBinary } from "../../../e2e/src/server.ts";

export type RegionNodeInfo = {
  readonly name: string;
  readonly region: string;
  readonly port: number;
  readonly internalPort: number;
  readonly url: string;
  readonly internalUrl: string;
  readonly lat: number;
  readonly lon: number;
};

export const REPLICATION_INTERVAL_MS = 200;

export class BenchCluster {
  readonly replicationIntervalMs = REPLICATION_INTERVAL_MS;
  readonly root: string;
  readonly binary: string;
  readonly s3Dir: string;
  readonly mailDir: string;
  readonly peerSecret: string;
  readonly gru: ClusterNode;
  readonly fra: ClusterNode;
  readonly gruInfo: RegionNodeInfo;
  readonly fraInfo: RegionNodeInfo;
  readonly #launched = new Set<ClusterNode>();
  #stopped = false;

  private constructor(
    root: string,
    binary: string,
    s3Dir: string,
    mailDir: string,
    peerSecret: string,
    gru: ClusterNode,
    fra: ClusterNode,
    gruInfo: RegionNodeInfo,
    fraInfo: RegionNodeInfo,
  ) {
    this.root = root;
    this.binary = binary;
    this.s3Dir = s3Dir;
    this.mailDir = mailDir;
    this.peerSecret = peerSecret;
    this.gru = gru;
    this.fra = fra;
    this.gruInfo = gruInfo;
    this.fraInfo = fraInfo;
  }

  static async create(): Promise<BenchCluster> {
    const binary = resolveServerBinary();
    const dotnetRoot = resolveDotnetRoot();
    const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-feat-bench-"));
    try {
      return await BenchCluster.#configure(root, binary, dotnetRoot);
    } catch (error) {
      fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
      throw error;
    }
  }

  static async #configure(root: string, binary: string, dotnetRoot: string | undefined): Promise<BenchCluster> {
    const secretsDir = path.join(root, "secrets");
    const s3Dir = path.join(root, "s3");
    const mailDir = path.join(root, "mail");
    fs.mkdirSync(secretsDir, { recursive: true });
    fs.mkdirSync(s3Dir, { recursive: true });
    fs.mkdirSync(mailDir, { recursive: true });

    const writeSecret = (name: string, value: string): string => {
      const file = path.join(secretsDir, name);
      fs.writeFileSync(file, `${value}\n`, { mode: 0o600 });
      return file;
    };

    const masterKey = `bench-master-${randomBytes(24).toString("hex")}`;
    const peerSecret = `bench-peer-${randomBytes(24).toString("hex")}`;
    const reserved = await reservePorts(4);
    const [p1, i1, p2, i2] = reserved.ports;
    await reserved.release();
    if (p1 === undefined || i1 === undefined || p2 === undefined || i2 === undefined) {
      throw new Error("failed to allocate four distinct TCP ports for cluster");
    }

    const peersFile = path.join(root, "peers.json");
    fs.writeFileSync(
      peersFile,
      JSON.stringify([
        { nodeId: "gru-1", region: "gru", host: "127.0.0.1", quicPort: 8443, internalHttpPort: i1 },
        { nodeId: "fra-1", region: "fra", host: "127.0.0.1", quicPort: 8443, internalHttpPort: i2 },
      ]),
    );

    const sharedEnv: Record<string, string> = {
      TS_MASTER_KEY_FILE: writeSecret("master_key", masterKey),
      TS_PEER_SECRET_FILE: writeSecret("peer_secret", peerSecret),
      TS_REPLICATION_INTERVAL_MS: String(REPLICATION_INTERVAL_MS),
      TS_INTERNAL_BIND: "127.0.0.1",
      TS_PEERS_FILE: peersFile,
      TS_S3_LOCAL_DIR: s3Dir,
      TS_TIERED_ENABLED: "true",
      TS_METRICS_FLUSH_INTERVAL_SECONDS: "1",
      TS_WEBHOOKS_ALLOW_LOOPBACK: "true",
      TS_SMTP_CAPTURE_DIR: mailDir,
      TS_AUTH_RATE_LIMIT_PER_MINUTE: "10000",
      TS_MAX_OBJECT_BYTES: "10485760",
      TS_OIDC_ISSUER: "https://bench.terrascale.local",
      TS_TENANCY_AUTHORITY_NODE: "gru-1",
    };

    const makeNode = (name: string, region: string, port: number, internalPort: number): ClusterNode => {
      const dataDir = path.join(root, `${name}-data`);
      fs.mkdirSync(dataDir, { recursive: true });
      return new ClusterNode(binary, dotnetRoot, {
        name,
        region,
        port,
        internalPort,
        dataDir,
        env: { ...sharedEnv, TS_INTERNAL_PORT: String(internalPort) },
      });
    };

    const gru = makeNode("gru-1", "gru", p1, i1);
    const fra = makeNode("fra-1", "fra", p2, i2);
    const gruInfo: RegionNodeInfo = {
      name: "gru-1",
      region: "gru",
      port: p1,
      internalPort: i1,
      url: gru.url,
      internalUrl: `http://127.0.0.1:${i1}`,
      lat: -23.5505,
      lon: -46.6333,
    };
    const fraInfo: RegionNodeInfo = {
      name: "fra-1",
      region: "fra",
      port: p2,
      internalPort: i2,
      url: fra.url,
      internalUrl: `http://127.0.0.1:${i2}`,
      lat: 50.1109,
      lon: 8.6821,
    };
    return new BenchCluster(root, binary, s3Dir, mailDir, peerSecret, gru, fra, gruInfo, fraInfo);
  }

  async start(timeoutMs = 30_000): Promise<void> {
    this.#launched.add(this.gru);
    this.#launched.add(this.fra);
    this.gru.start();
    this.fra.start();
    await Promise.all([this.gru.waitReady(timeoutMs), this.fra.waitReady(timeoutMs)]);
  }

  running(node: ClusterNode): boolean {
    return this.#launched.has(node) && node.exited === undefined;
  }

  async ensureRunning(node: ClusterNode, timeoutMs = 30_000): Promise<void> {
    if (this.#stopped) {
      throw new Error(`cluster already stopped; cannot restart ${node.spec.name}`);
    }
    if (!this.running(node)) {
      this.#launched.add(node);
      node.start();
    }
    await node.waitReady(timeoutMs);
  }

  async stopNode(node: ClusterNode): Promise<void> {
    await node.stop();
    if (this.running(node)) {
      throw new Error(`${node.spec.name} did not exit after stop`);
    }
  }

  async stop(): Promise<void> {
    if (this.#stopped) {
      return;
    }
    this.#stopped = true;
    try {
      const results = await Promise.allSettled([this.gru.stop(), this.fra.stop()]);
      const failed = results.find((result): result is PromiseRejectedResult => result.status === "rejected");
      if (failed !== undefined) {
        throw failed.reason;
      }
    } finally {
      fs.rmSync(this.root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
    }
  }
}
