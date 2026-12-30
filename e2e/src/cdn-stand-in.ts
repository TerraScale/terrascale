import { createHmac } from "node:crypto";
import { createServer, type Server } from "node:http";
import type { AddressInfo } from "node:net";
import { serverFeatures } from "./server.ts";

export type PurgeRecord = { readonly at: number; readonly node: string; readonly status: number; readonly tags: readonly string[] };

type Entry = { readonly body: unknown; readonly tags: readonly string[]; readonly freshUntil: number; readonly staleUntil: number };

export type EdgeRead = { readonly body: unknown; readonly hit: boolean; readonly startedAt: number };

const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

export class CdnStandIn {
  readonly baseUrl: string;
  readonly purges: PurgeRecord[] = [];
  storingMs = 0;
  readonly #server: Server;
  readonly #entries = new Map<string, Entry>();
  #ratePerSecond = Number.POSITIVE_INFINITY;
  #burst = Number.POSITIVE_INFINITY;
  #tokens = Number.POSITIVE_INFINITY;
  #filledAt = Date.now();
  #refusing: (node: string) => boolean = () => false;

  private constructor(server: Server, port: number) {
    this.#server = server;
    this.baseUrl = `http://127.0.0.1:${port}`;
  }

  static async start(latencyMs = 100): Promise<CdnStandIn> {
    let instance: CdnStandIn | undefined;
    const server = createServer((req, res) => {
      const chunks: Buffer[] = [];
      req.on("data", (chunk: Buffer) => chunks.push(chunk));
      req.on("end", () => {
        const { tags } = JSON.parse(Buffer.concat(chunks).toString("utf8")) as { tags: string[] };
        const node = /^\/([^/]+)\//.exec(req.url ?? "")?.[1] ?? "";
        void delay(latencyMs).then(() => {
          const status = instance?.purge(node, tags) ?? 500;
          res.writeHead(status, { "content-type": "application/json", ...(status === 429 ? { "retry-after": String(instance?.secondsToNext() ?? 1) } : {}) });
          res.end(JSON.stringify({ success: status === 200 }));
        });
      });
    });
    await new Promise<void>((resolve, reject) => {
      server.once("error", reject);
      server.listen(0, "127.0.0.1", resolve);
    });
    instance = new CdnStandIn(server, (server.address() as AddressInfo).port);
    return instance;
  }

  limit(ratePerSecond: number, burst: number): void {
    this.#ratePerSecond = ratePerSecond;
    this.#burst = burst;
    this.#tokens = burst;
    this.#filledAt = Date.now();
  }

  refuse(when: (node: string) => boolean): void {
    this.#refusing = when;
  }

  clear(): void {
    this.#entries.clear();
    this.purges.length = 0;
  }

  purge(node: string, tags: readonly string[]): number {
    const at = Date.now();
    const status = this.#refusing(node) || !this.#take(at) ? 429 : 200;
    this.purges.push({ at, node, status, tags });
    if (status === 200) {
      for (const [key, entry] of this.#entries) {
        if (entry.tags.some((tag) => tags.includes(tag))) {
          this.#entries.delete(key);
        }
      }
    }
    return status;
  }

  async read(location: string, origin: string, projectId: string, path: string): Promise<EdgeRead> {
    const key = `${location} ${path}`;
    const startedAt = Date.now();
    const cached = this.#entries.get(key);
    if (cached !== undefined && startedAt < cached.staleUntil) {
      if (startedAt >= cached.freshUntil) {
        void this.#fill(key, origin, projectId, path).catch(() => undefined);
      }
      return { body: cached.body, hit: true, startedAt };
    }
    return { body: await this.#fill(key, origin, projectId, path), hit: false, startedAt };
  }

  async close(): Promise<void> {
    this.#server.closeAllConnections();
    await new Promise<void>((resolve) => { this.#server.close(() => resolve()); });
  }

  secondsToNext(): number {
    return this.#ratePerSecond === Number.POSITIVE_INFINITY ? 1 : Math.max(1, Math.ceil((1 - this.#tokens) / this.#ratePerSecond));
  }

  #take(at: number): boolean {
    if (this.#ratePerSecond === Number.POSITIVE_INFINITY) {
      return true;
    }
    this.#tokens = Math.min(this.#burst, this.#tokens + ((at - this.#filledAt) / 1000) * this.#ratePerSecond);
    this.#filledAt = at;
    if (this.#tokens < 1) {
      return false;
    }
    this.#tokens -= 1;
    return true;
  }

  static signed(projectId: string, path: string): Readonly<Record<string, string>> {
    const seconds = Math.floor(Date.now() / 1000);
    const pathname = path.split("?")[0] ?? path;
    const mac = createHmac("sha256", serverFeatures.edgeReadSigningKey).update(`edge-auth:v0\n${projectId}\n${pathname}\n${seconds}`).digest("base64url");
    return { "x-ts-edge-auth": `v0.${seconds}.${mac}` };
  }

  async #fill(key: string, origin: string, projectId: string, path: string): Promise<unknown> {
    const response = await fetch(`${origin}${path}`, { headers: CdnStandIn.signed(projectId, path), signal: AbortSignal.timeout(10_000) });
    const body: unknown = await response.json();
    if (response.status !== 200) {
      throw new Error(`edge fill of ${path} answered ${response.status} ${JSON.stringify(body)}`);
    }
    const storingMs = this.storingMs;
    if (storingMs > 0) {
      await delay(storingMs);
    }
    const policy = /max-age=(\d+), stale-while-revalidate=(\d+)/.exec(response.headers.get("cloudflare-cdn-cache-control") ?? "");
    if (policy !== null) {
      const freshUntil = Date.now() + Number(policy[1]) * 1000;
      const tags = (response.headers.get("cache-tag") ?? "").split(",").filter((tag) => tag.length > 0);
      this.#entries.set(key, { body, tags, freshUntil, staleUntil: freshUntil + Number(policy[2]) * 1000 });
    }
    return body;
  }
}
