import { createServer, type Server } from "node:http";
import type { AddressInfo } from "node:net";
import { fail } from "./assert.ts";

export type CapturedPurgeRequest = {
  readonly method: string;
  readonly path: string;
  readonly authorization: string | undefined;
  readonly tags: readonly string[];
};

const MAX_RECORDS = 500;

export class CloudflarePurgeCapture {
  readonly baseUrl: string;
  readonly #server: Server;
  readonly #requests: CapturedPurgeRequest[] = [];
  readonly #waiters = new Set<() => void>();
  #closed = false;

  private constructor(server: Server, port: number) {
    this.#server = server;
    this.baseUrl = `http://127.0.0.1:${port}`;
  }

  static async start(): Promise<CloudflarePurgeCapture> {
    let instance: CloudflarePurgeCapture | undefined;
    const server = createServer((req, res) => {
      const chunks: Buffer[] = [];
      req.on("data", (chunk: Buffer) => chunks.push(chunk));
      req.on("end", () => {
        const raw = Buffer.concat(chunks).toString("utf8");
        let tags: string[] = [];
        try {
          const parsed: unknown = JSON.parse(raw);
          if (typeof parsed === "object" && parsed !== null && "tags" in parsed && Array.isArray(parsed.tags)) {
            tags = parsed.tags.filter((tag): tag is string => typeof tag === "string");
          }
        } catch {
          tags = [];
        }
        if (instance !== undefined) {
          instance.#record({
            method: req.method ?? "",
            path: req.url ?? "",
            authorization: typeof req.headers["authorization"] === "string" ? req.headers["authorization"] : undefined,
            tags,
          });
        }
        res.writeHead(200, { "content-type": "application/json" });
        res.end('{"success":true,"errors":[],"messages":[],"result":{"id":"e2e"}}');
      });
    });
    await new Promise<void>((resolve, reject) => {
      server.once("error", reject);
      server.listen(0, "127.0.0.1", () => {
        server.off("error", reject);
        resolve();
      });
    });
    const address = server.address() as AddressInfo;
    instance = new CloudflarePurgeCapture(server, address.port);
    return instance;
  }

  clear(): void {
    this.#requests.length = 0;
  }

  snapshot(): readonly CapturedPurgeRequest[] {
    return [...this.#requests];
  }

  async waitForTags(
    expectedPath: string,
    expectedAuth: string,
    requiredTags: readonly string[],
    timeoutMs = 3_000,
  ): Promise<readonly CapturedPurgeRequest[]> {
    const deadline = Date.now() + timeoutMs;
    for (;;) {
      const matching = this.#requests.filter(
        (req) => req.method === "POST" && req.path === expectedPath && req.authorization === expectedAuth,
      );
      const seenTags = new Set<string>();
      for (const req of matching) {
        for (const tag of req.tags) {
          seenTags.add(tag);
        }
      }
      if (requiredTags.every((tag) => seenTags.has(tag))) {
        return matching;
      }
      const remaining = deadline - Date.now();
      if (remaining <= 0) {
        fail(
          `Cloudflare purge did not deliver tags ${JSON.stringify(requiredTags)} to POST ${expectedPath} within ${timeoutMs}ms (seen ${JSON.stringify(this.#requests)})`,
        );
      }
      await this.#waitForEvent(remaining);
    }
  }

  async close(): Promise<void> {
    if (this.#closed) {
      return;
    }
    this.#closed = true;
    this.#server.closeAllConnections();
    await new Promise<void>((resolve) => {
      this.#server.close(() => resolve());
    });
  }

  #record(request: CapturedPurgeRequest): void {
    this.#requests.push(request);
    if (this.#requests.length > MAX_RECORDS) {
      this.#requests.splice(0, this.#requests.length - MAX_RECORDS);
    }
    for (const wake of this.#waiters) {
      wake();
    }
    this.#waiters.clear();
  }

  #waitForEvent(ms: number): Promise<void> {
    return new Promise((resolve) => {
      const timer = setTimeout(() => {
        this.#waiters.delete(onWake);
        resolve();
      }, Math.max(1, ms));
      const onWake = (): void => {
        clearTimeout(timer);
        resolve();
      };
      this.#waiters.add(onWake);
    });
  }
}
