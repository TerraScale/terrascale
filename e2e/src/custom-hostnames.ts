import { randomUUID } from "node:crypto";
import { createServer, type IncomingMessage, type Server } from "node:http";
import type { AddressInfo } from "node:net";
import { json } from "node:stream/consumers";
import { obj, str, type JsonObject } from "./assert.ts";

export type CustomHostname = {
  readonly id: string;
  readonly hostname: string;
  readonly custom_metadata: JsonObject;
  status: string;
  ssl: JsonObject;
};

const validation = (hostname: string): JsonObject => ({
  status: "pending_validation",
  validation_records: [{ status: "pending", txt_name: `_acme-challenge.${hostname}`, txt_value: randomUUID() }],
});

export class CustomHostnamesMock {
  readonly baseUrl: string;
  readonly hostnames = new Map<string, CustomHostname>();
  readonly txt = new Map<string, string>();
  readonly patches: JsonObject[] = [];
  readonly checks: string[] = [];
  restarts = true;
  readonly #server: Server;

  private constructor(server: Server) {
    this.#server = server;
    this.baseUrl = `http://127.0.0.1:${(server.address() as AddressInfo).port}`;
  }

  static async start(): Promise<CustomHostnamesMock> {
    let mock: CustomHostnamesMock | undefined;
    const server = createServer((req, res) => {
      void (async () => {
        const [status, body] = await mock!.#answer(req, new URL(req.url ?? "/", "http://127.0.0.1"));
        res.writeHead(status, { "content-type": "application/json" }).end(JSON.stringify(body));
      })().catch((error: unknown) => res.writeHead(500).end(String(error)));
    });
    await new Promise<void>((resolve, reject) => server.once("error", reject).listen(0, "127.0.0.1", resolve));
    mock = new CustomHostnamesMock(server);
    return mock;
  }

  async close(): Promise<void> {
    this.#server.closeAllConnections();
    await new Promise<void>((resolve) => this.#server.close(() => resolve()));
  }

  async #answer(req: IncomingMessage, url: URL): Promise<[number, JsonObject]> {
    if (url.pathname === "/dns-query" || url.pathname === "/resolve") {
      const name = url.searchParams.get("name") ?? "";
      const value = this.txt.get(name);
      return [200, { Status: 0, Answer: value === undefined ? [] : [{ name, type: 16, TTL: 300, data: `"${value}"` }] }];
    }
    const id = url.pathname.split("/custom_hostnames/")[1];
    const found = [...this.hostnames.values()].filter((item) => (id === undefined ? item.hostname === url.searchParams.get("hostname") : item.id === id));
    const result = (value: unknown): [number, JsonObject] => [200, { success: true, errors: [], messages: [], result: value }];
    if (req.method === "GET") {
      return result(found);
    }
    if (req.method === "POST") {
      const body = obj(await json(req), "new custom hostname");
      const hostname = str(body["hostname"], "hostname");
      const created = { id: randomUUID(), hostname, custom_metadata: obj(body["custom_metadata"], "metadata"), status: "pending", ssl: { ...obj(body["ssl"], "ssl"), ...validation(hostname) } };
      this.hostnames.set(hostname, created);
      this.checks.push(hostname);
      return result(created);
    }
    const [current] = found;
    if (current === undefined) {
      return [404, { success: false, errors: [{ code: 1436, message: "The custom hostname was not found." }], messages: [], result: null }];
    }
    if (req.method === "DELETE") {
      this.hostnames.delete(current.hostname);
      return result({ id: current.id });
    }
    const body = obj(await json(req), "custom hostname change");
    this.patches.push(body);
    this.checks.push(current.hostname);
    if (this.restarts) {
      current.status = "pending";
      current.ssl = { ...obj(body["ssl"], "ssl"), ...validation(current.hostname) };
    }
    return result(current);
  }
}
