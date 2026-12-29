import { randomBytes } from "node:crypto";
import fs from "node:fs";
import net from "node:net";
import os from "node:os";
import path from "node:path";
import { num, obj, ok, str } from "./assert.ts";
import { CdnStandIn } from "./cdn-stand-in.ts";
import { ClusterNode } from "./cluster.ts";
import { expectJson, expectStatus, HttpClient } from "./http.ts";
import { linkToken, waitForMail } from "./mail.ts";
import { upgradeToPro } from "./phases/files-billing.ts";
import { resolveRuntimeOf } from "./previous-server.ts";
import { reservePorts, serverFeatures, serverLimits, startLimitMs } from "./server.ts";

const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

const regionOf = (name: string): string => name.split("-")[0] ?? name;

class Link {
  readonly #server: net.Server;
  readonly #sockets = new Set<net.Socket>();
  #open = true;

  private constructor(server: net.Server) {
    this.#server = server;
  }

  static async start(target: number, delayMs: number): Promise<{ link: Link; port: number }> {
    const server = net.createServer();
    const link = new Link(server);
    server.on("connection", (inbound) => {
      if (!link.#open) {
        inbound.destroy();
        return;
      }
      const outbound = net.connect(target, "127.0.0.1");
      for (const [from, to] of [[inbound, outbound], [outbound, inbound]] as const) {
        link.#sockets.add(from);
        from.on("error", () => to.destroy());
        from.on("close", () => { link.#sockets.delete(from); setTimeout(() => to.destroy(), delayMs); });
        from.on("data", (bytes: Buffer) => { setTimeout(() => { if (link.#open && !to.destroyed) to.write(bytes); }, delayMs); });
      }
    });
    await new Promise<void>((resolve) => { server.listen(0, "127.0.0.1", resolve); });
    return { link, port: (server.address() as net.AddressInfo).port };
  }

  set(open: boolean): void {
    this.#open = open;
    if (!open) {
      for (const socket of this.#sockets) socket.destroy();
    }
  }

  close(): void {
    this.set(false);
    this.#server.close();
  }
}

export class PurgeCluster {
  readonly names: readonly string[];
  readonly cdn: CdnStandIn;
  readonly #root: string;
  readonly #nodes = new Map<string, ClusterNode>();
  readonly #ports = new Map<string, { readonly port: number; readonly internal: number }>();
  readonly #links = new Map<string, Link>();
  readonly #writes = new Map<string, { readonly n: number; readonly at: number }[]>();
  readonly #oldFor = new Map<string, number>();
  readonly #env: Readonly<Record<string, string>>;
  readonly #mailDir: string;
  #next = 0;
  token = "";
  projectId = "";
  database = "";

  private constructor(root: string, names: readonly string[], cdn: CdnStandIn, cacheSeconds: { readonly fresh: number; readonly stale: number }) {
    this.#root = root;
    this.names = names;
    this.cdn = cdn;
    this.#mailDir = path.join(root, "mail");
    fs.mkdirSync(this.#mailDir);
    const secret = (name: string): string => {
      const file = path.join(root, name);
      fs.writeFileSync(file, `purges-${name}-${randomBytes(24).toString("hex")}\n`, { mode: 0o600 });
      return file;
    };
    this.#env = {
      TS_MASTER_KEY_FILE: secret("master_key"),
      TS_PEER_SECRET_FILE: secret("peer_secret"),
      TS_REPLICATION_INTERVAL_MS: "250",
      TS_INTERNAL_BIND: "127.0.0.1",
      TS_OIDC_ISSUER: "http://purge-cluster.test",
      TS_SMTP_CAPTURE_DIR: this.#mailDir,
      TS_PLATFORM_SPLIT: "true",
      TS_TENANCY_AUTHORITY_NODE: names[0] ?? "",
      TS_CONTAINERS_AUTHORITY_NODE: names[0] ?? "",
      TS_AUTH_RATE_LIMIT_PER_MINUTE: "6000",
      TS_STRIPE_WEBHOOK_SECRET: serverLimits.stripeWebhookSecret,
      TS_STRIPE_PRICE_PRO: serverLimits.stripeProPriceId,
      TS_EDGE_READ_SIGNING_KEY: serverFeatures.edgeReadSigningKey,
      TS_CF_ZONE_ID: serverFeatures.cloudflareZoneId,
      TS_CF_PURGE_TOKEN: serverFeatures.cloudflarePurgeToken,
      TS_READ_CDN_TTL_SECONDS: String(cacheSeconds.fresh),
      TS_READ_CDN_SWR_SECONDS: String(cacheSeconds.stale),
    };
  }

  static async start(names: readonly string[], binaryOf: (name: string) => string, oneWayMs: (from: string, to: string) => number = () => 0, cacheSeconds?: { readonly fresh: number; readonly stale: number }): Promise<PurgeCluster> {
    const root = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-purges-e2e-"));
    const cluster = new PurgeCluster(root, names, await CdnStandIn.start(), cacheSeconds ?? { fresh: serverFeatures.readCdnTtlSeconds, stale: serverFeatures.readCdnSwrSeconds });
    try {
      const { ports } = await reservePorts(names.length * 2);
      names.forEach((name, i) => cluster.#ports.set(name, { port: ports[i * 2] ?? 0, internal: ports[i * 2 + 1] ?? 0 }));
      for (const from of names) {
        const peers = [];
        for (const to of names) {
          const internal = cluster.#portsOf(to).internal;
          let port = internal;
          if (from !== to) {
            const started = await Link.start(internal, oneWayMs(from, to));
            cluster.#links.set(`${from}>${to}`, started.link);
            port = started.port;
          }
          peers.push({ nodeId: to, region: regionOf(to), host: "127.0.0.1", internalHttpPort: port });
        }
        fs.writeFileSync(path.join(root, `${from}-peers.json`), JSON.stringify(peers));
      }
      await Promise.all(names.map((name) => cluster.boot(name, binaryOf(name))));
      await cluster.#signUp();
      return cluster;
    } catch (error) {
      const logs = cluster.logs();
      await cluster.close();
      throw new Error(`${error instanceof Error ? error.message : String(error)}\n${logs}`);
    }
  }

  async boot(name: string, binary: string): Promise<void> {
    const { port, internal } = this.#portsOf(name);
    const dataDir = path.join(this.#root, `${name}-data`);
    fs.mkdirSync(dataDir, { recursive: true });
    const node = new ClusterNode(binary, resolveRuntimeOf(binary), {
      name, region: regionOf(name), port, internalPort: internal, dataDir,
      env: { ...this.#env, TS_INTERNAL_PORT: String(internal), TS_PEERS_FILE: path.join(this.#root, `${name}-peers.json`), TS_CF_PURGE_API_BASE_URL: `${this.cdn.baseUrl}/${name}` },
    });
    this.#nodes.set(name, node);
    node.start();
    await node.waitReady(startLimitMs);
  }

  node(name: string): ClusterNode {
    const node = this.#nodes.get(name);
    ok(node !== undefined, `node ${name}`);
    return node;
  }

  connect(name: string, open: boolean): void {
    for (const [pair, link] of this.#links) {
      if (pair.split(">").includes(name)) link.set(open);
    }
  }

  http(name: string): HttpClient {
    return new HttpClient(this.node(name).url);
  }

  documentPath(collection: string, id: string): string {
    return `${this.database}/collections/${collection}/documents/${id}`;
  }

  async create(collection: string, ids: readonly string[]): Promise<void> {
    const [first] = this.names;
    ok(first !== undefined, "a node");
    expectJson(await this.http(first).post(`${this.database}/collections`, { name: collection, mode: "Schemaless" }, { token: this.token }), 201, collection);
    for (const id of ids) {
      expectJson(await this.http(first).post(`${this.database}/collections/${collection}/documents`, { id, n: 0 }, { token: this.token }), 201, id);
    }
    await this.settled(collection, ids, 0);
  }

  async settled(collection: string, ids: readonly string[], n: number, names = this.names): Promise<void> {
    const deadline = Date.now() + 30_000;
    for (const name of names) {
      for (const id of ids) {
        for (;;) {
          const response = await this.http(name).get(this.documentPath(collection, id), { token: this.token });
          if (response.status === 200 && num(obj(obj(response.body, id)["data"], id)["n"], id) >= n) break;
          ok(Date.now() < deadline, `${name} has ${id} at ${n} in time (${response.status})`);
          await delay(50);
        }
      }
    }
  }

  async write(name: string, collection: string, id: string): Promise<number> {
    this.#next += 1;
    const n = this.#next;
    const documentPath = this.documentPath(collection, id);
    expectJson(await this.http(name).send("PATCH", documentPath, { token: this.token, json: { n } }), 200, `write ${id} on ${name}`);
    const made = this.#writes.get(documentPath) ?? [];
    made.push({ n, at: Date.now() });
    this.#writes.set(documentPath, made);
    return n;
  }

  async read(location: string, name: string, collection: string, id: string): Promise<number> {
    const documentPath = this.documentPath(collection, id);
    const seen = await this.cdn.read(location, this.node(name).url, this.projectId, documentPath);
    const n = num(obj(obj(seen.body, "edge read")["data"], "edge read data")["n"], "n");
    const newer = (this.#writes.get(documentPath) ?? []).filter((write) => write.n > n && write.at < seen.startedAt);
    const [oldest] = newer;
    if (oldest !== undefined) {
      const key = `${oldest.n} ${location}`;
      this.#oldFor.set(key, Math.max(this.#oldFor.get(key) ?? 0, seen.startedAt - oldest.at));
    }
    return n;
  }

  oldAnswers(): number[] {
    return [...this.#oldFor.values()].sort((a, b) => a - b);
  }

  forgetReads(): void {
    this.#oldFor.clear();
    this.#writes.clear();
  }

  logs(): string {
    return [...this.#nodes].map(([name, node]) => `--- ${name} ---\n${node.logs.dump()}`).join("\n");
  }

  async close(): Promise<void> {
    await Promise.all([...this.#nodes.values()].map((node) => node.stop()));
    for (const link of this.#links.values()) link.close();
    await this.cdn.close();
    fs.rmSync(this.#root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }

  #portsOf(name: string): { readonly port: number; readonly internal: number } {
    const ports = this.#ports.get(name);
    ok(ports !== undefined, `ports of ${name}`);
    return ports;
  }

  async #signUp(): Promise<void> {
    const [first] = this.names;
    ok(first !== undefined, "a node");
    const http = this.http(first);
    const email = `purges-${randomBytes(4).toString("hex")}@example.com`;
    const registered = expectJson(await http.post("/auth/register", { email, password: "correct-horse-battery-staple", name: "Purges" }), 201, "register");
    this.token = str(registered["token"], "token");
    const mail = await waitForMail(this.#mailDir, email, "Verify", new Set<string>(), 15_000);
    expectStatus(await http.post("/auth/verify-email", { token: linkToken(mail, "/verify-email") }, { token: this.token }), 200, "verify");
    await upgradeToPro(http, str(obj(registered["user"], "user")["id"], "user id"));
    this.projectId = str(expectJson(await http.post("/projects", { name: "purges" }, { token: this.token }), 201, "project")["id"], "project id");
    expectJson(await http.post(`/projects/${this.projectId}/databases`, { name: "main", regions: [...new Set(this.names.map(regionOf))] }, { token: this.token }), 201, "database");
    this.database = `/projects/${this.projectId}/databases/main`;
  }
}
