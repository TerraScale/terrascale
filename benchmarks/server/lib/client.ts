import { brotliDecompressSync, gunzipSync } from "node:zlib";

export type Reply = {
  readonly status: number;
  readonly head: string;
  readonly body: Buffer;
  readonly wireBytes: number;
};

type Pending = {
  readonly resolve: (reply: Reply) => void;
  readonly reject: (error: Error) => void;
};

const headEnd = Buffer.from("\r\n\r\n");
const lineEnd = Buffer.from("\r\n");

function headerValue(head: string, name: string): string | undefined {
  const at = head.toLowerCase().indexOf(`\r\n${name}:`);
  if (at < 0) {
    return undefined;
  }
  const start = at + name.length + 3;
  const end = head.indexOf("\r\n", start);
  return head.slice(start, end < 0 ? undefined : end).trim();
}

export const header = (reply: Reply, name: string): string | undefined => headerValue(reply.head, name.toLowerCase());

export const decoded = (reply: Reply): Buffer => {
  const encoding = header(reply, "content-encoding");
  return encoding === "br" ? brotliDecompressSync(reply.body) : encoding === "gzip" ? gunzipSync(reply.body) : reply.body;
};

function parseChunked(data: Buffer, from: number): { readonly body: Buffer; readonly end: number } | undefined {
  const parts: Buffer[] = [];
  let at = from;
  for (;;) {
    const line = data.indexOf(lineEnd, at);
    if (line < 0) {
      return undefined;
    }
    const size = Number.parseInt(data.toString("latin1", at, line), 16);
    const start = line + 2;
    if (data.length < start + size + 2) {
      return undefined;
    }
    if (size === 0) {
      return { body: Buffer.concat(parts), end: start + 2 };
    }
    parts.push(data.subarray(start, start + size));
    at = start + size + 2;
  }
}

export class Connection {
  readonly #host: string;
  readonly #port: number;
  #socket: Bun.Socket<undefined> | undefined;
  #chunks: Buffer[] = [];
  #size = 0;
  #expected = -1;
  #pending: Pending | undefined;
  #unsent: Buffer | undefined;

  private constructor(host: string, port: number) {
    this.#host = host;
    this.#port = port;
  }

  static async open(baseUrl: string): Promise<Connection> {
    const url = new URL(baseUrl);
    const connection = new Connection(url.hostname, Number(url.port));
    await connection.#connect();
    return connection;
  }

  send(payload: Buffer): Promise<Reply> {
    return new Promise<Reply>((resolve, reject) => {
      if (this.#socket === undefined || this.#pending !== undefined) {
        reject(new Error("connection is busy or closed"));
        return;
      }
      this.#pending = { resolve, reject };
      this.#write(payload);
    });
  }

  close(): void {
    this.#socket?.end();
    this.#socket = undefined;
  }

  async #connect(): Promise<void> {
    this.#socket = await Bun.connect({
      hostname: this.#host,
      port: this.#port,
      socket: {
        data: (_, chunk) => this.#receive(chunk),
        drain: () => {
          const rest = this.#unsent;
          this.#unsent = undefined;
          if (rest !== undefined) {
            this.#write(rest);
          }
        },
        close: () => this.#fail(new Error("connection closed by the server")),
        error: (_, error) => this.#fail(error),
      },
    });
    this.#socket.setNoDelay(true);
  }

  #write(payload: Buffer): void {
    const written = this.#socket?.write(payload) ?? -1;
    if (written >= 0 && written < payload.length) {
      this.#unsent = payload.subarray(written);
    }
  }

  #fail(error: Error): void {
    const pending = this.#pending;
    this.#pending = undefined;
    this.#socket = undefined;
    pending?.reject(error);
  }

  #receive(chunk: Buffer): void {
    this.#chunks.push(Buffer.from(chunk));
    this.#size += chunk.length;
    if (this.#expected > this.#size) {
      return;
    }
    const data = this.#chunks.length === 1 ? (this.#chunks[0] as Buffer) : Buffer.concat(this.#chunks);
    this.#chunks = [data];
    const split = data.indexOf(headEnd);
    if (split < 0) {
      return;
    }
    const head = data.toString("latin1", 0, split);
    const status = Number(head.slice(9, 12));
    const from = split + 4;
    const length = headerValue(head, "content-length");
    if (length !== undefined || status === 204 || status === 304) {
      const end = from + Number(length ?? 0);
      if (data.length < end) {
        this.#expected = end;
        return;
      }
      this.#complete({ status, head, body: data.subarray(from, end), wireBytes: end });
      return;
    }
    const chunked = parseChunked(data, from);
    if (chunked !== undefined) {
      this.#complete({ status, head, body: chunked.body, wireBytes: chunked.end });
    }
  }

  #complete(reply: Reply): void {
    const pending = this.#pending;
    this.#pending = undefined;
    this.#chunks = [];
    this.#size = 0;
    this.#expected = -1;
    pending?.resolve(reply);
  }
}

export type RequestSpec = {
  readonly method: string;
  readonly path: string;
  readonly token?: string;
  readonly json?: unknown;
  readonly body?: Buffer;
  readonly headers?: Readonly<Record<string, string>>;
};

export function encodeRequest(spec: RequestSpec): Buffer {
  const body = spec.body ?? (spec.json === undefined ? undefined : Buffer.from(JSON.stringify(spec.json)));
  let head = `${spec.method} ${spec.path} HTTP/1.1\r\nHost: 127.0.0.1\r\n`;
  if (spec.token !== undefined) {
    head += `Authorization: Bearer ${spec.token}\r\n`;
  }
  for (const [name, value] of Object.entries(spec.headers ?? {})) {
    head += `${name}: ${value}\r\n`;
  }
  if (spec.json !== undefined) {
    head += "Content-Type: application/json\r\n";
  }
  if (body !== undefined || spec.method !== "GET") {
    head += `Content-Length: ${body?.length ?? 0}\r\n`;
  }
  const encoded = Buffer.from(`${head}\r\n`, "latin1");
  return body === undefined ? encoded : Buffer.concat([encoded, body]);
}

export class Api {
  readonly baseUrl: string;
  readonly token: string | undefined;
  readonly #idle: Connection[] = [];

  constructor(baseUrl: string, token?: string) {
    this.baseUrl = baseUrl;
    this.token = token;
  }

  async send(spec: RequestSpec): Promise<Reply> {
    const connection = this.#idle.pop() ?? (await Connection.open(this.baseUrl));
    const token = spec.token ?? this.token;
    const reply = await connection.send(encodeRequest(token === undefined ? spec : { ...spec, token }));
    this.#idle.push(connection);
    return reply;
  }

  async expect(status: number, spec: RequestSpec): Promise<Reply> {
    const reply = await this.send(spec);
    if (reply.status !== status) {
      throw new Error(`${spec.method} ${spec.path} -> ${reply.status}, expected ${status}: ${reply.body.toString("utf8", 0, 500)}`);
    }
    return reply;
  }

  async json(status: number, spec: RequestSpec): Promise<Record<string, unknown>> {
    const reply = await this.expect(status, spec);
    return JSON.parse(reply.body.toString("utf8")) as Record<string, unknown>;
  }

  close(): void {
    for (const connection of this.#idle.splice(0)) {
      connection.close();
    }
  }
}
