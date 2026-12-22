import { createHash } from "node:crypto";
import { createServer, type IncomingMessage, type Server, type ServerResponse } from "node:http";
import type { AddressInfo } from "node:net";

export type SentUploads = { requests: number; bytes: number };

export class ObjectStoreCapture {
  readonly url: string;
  readonly background: SentUploads = { requests: 0, bytes: 0 };
  readonly customer: SentUploads = { requests: 0, bytes: 0 };
  failNextUpload = false;
  readonly #server: Server;
  readonly #objects: Map<string, Buffer>;

  private constructor(server: Server, objects: Map<string, Buffer>, port: number) {
    this.#server = server;
    this.#objects = objects;
    this.url = `http://127.0.0.1:${port}`;
  }

  static async start(): Promise<ObjectStoreCapture> {
    let store: ObjectStoreCapture | undefined;
    const server = createServer((req, res) => {
      const chunks: Buffer[] = [];
      req.on("data", (chunk: Buffer) => chunks.push(chunk));
      req.on("end", () => {
        if (store !== undefined) store.#answer(req, res, Buffer.concat(chunks));
      });
    });
    await new Promise<void>((resolve) => server.listen(0, "127.0.0.1", resolve));
    store = new ObjectStoreCapture(server, new Map(), (server.address() as AddressInfo).port);
    return store;
  }

  async close(): Promise<void> {
    this.#server.closeAllConnections();
    await new Promise<void>((resolve) => this.#server.close(() => resolve()));
  }

  #answer(req: IncomingMessage, res: ServerResponse, body: Buffer): void {
    const { pathname, searchParams } = new URL(req.url ?? "/", this.url);
    const xml = (text: string): void => void res.writeHead(200, { "content-type": "application/xml" }).end(text);
    const part = searchParams.get("partNumber");
    if (req.method === "PUT" || (req.method === "POST" && !searchParams.has("delete"))) {
      const sent = pathname.includes("/blobs/") ? this.customer : this.background;
      sent.requests += 1;
      sent.bytes += body.length;
      if (this.failNextUpload) {
        this.failNextUpload = false;
        res.writeHead(503).end();
      } else if (searchParams.has("uploads")) {
        xml("<InitiateMultipartUploadResult><UploadId>e2e</UploadId></InitiateMultipartUploadResult>");
      } else if (req.method === "POST") {
        const parts = [...this.#objects.keys()].filter((key) => key.startsWith(`${pathname}#`)).sort();
        this.#objects.set(pathname, Buffer.concat(parts.map((key) => this.#objects.get(key) ?? Buffer.alloc(0))));
        parts.forEach((key) => this.#objects.delete(key));
        xml('<CompleteMultipartUploadResult><ETag>"e2e"</ETag></CompleteMultipartUploadResult>');
      } else {
        this.#objects.set(part === null ? pathname : `${pathname}#${part.padStart(5, "0")}`, body);
        res.writeHead(200, { etag: `"${createHash("md5").update(body).digest("hex")}"` }).end();
      }
      return;
    }
    if (searchParams.has("list-type")) {
      xml("<ListBucketResult><IsTruncated>false</IsTruncated></ListBucketResult>");
      return;
    }
    if (req.method === "DELETE") {
      this.#objects.delete(pathname);
      res.writeHead(204).end();
      return;
    }
    const stored = this.#objects.get(pathname);
    if (stored === undefined) {
      res.writeHead(404, { "content-type": "application/xml" }).end(req.method === "HEAD" ? undefined : "<Error><Code>NoSuchKey</Code></Error>");
      return;
    }
    const range = /^bytes=(\d+)-(\d*)$/.exec(req.headers.range ?? "");
    const start = Number(range?.[1] ?? 0);
    const end = Math.min(range?.[2] ? Number(range[2]) : stored.length - 1, stored.length - 1);
    const slice = stored.subarray(start, end + 1);
    res.writeHead(range === null ? 200 : 206, {
      etag: '"e2e"',
      "content-type": "application/octet-stream",
      "content-length": String(slice.length),
      ...(range === null ? {} : { "content-range": `bytes ${start}-${end}/${stored.length}` }),
    });
    res.end(req.method === "HEAD" ? undefined : slice);
  }
}
