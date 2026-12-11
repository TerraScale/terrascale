import http from "node:http";
import { fail, obj, type JsonObject } from "./assert.ts";

export type HttpResponse = {
  readonly status: number;
  readonly headers: Headers;
  readonly text: string;
  readonly body: unknown;
};

export type BinaryResponse = {
  readonly status: number;
  readonly headers: Headers;
  readonly bytes: Buffer;
};

export type RequestOptions = {
  readonly token?: string | undefined;
  readonly json?: unknown;
  readonly body?: string | Uint8Array;
  readonly contentType?: string;
  readonly headers?: Readonly<Record<string, string>>;
  readonly redirect?: "follow" | "manual";
};

const parseBody = (text: string, contentType: string | null): unknown => {
  if (text.length === 0 || contentType === null || !contentType.includes("json")) {
    return undefined;
  }
  try {
    return JSON.parse(text);
  } catch {
    return undefined;
  }
};

export class HttpClient {
  readonly baseUrl: string;

  constructor(baseUrl: string) {
    this.baseUrl = baseUrl;
  }

  async send(method: string, path: string, options: RequestOptions = {}): Promise<HttpResponse> {
    const headers = new Headers(options.headers);
    if (options.token !== undefined) {
      headers.set("authorization", `Bearer ${options.token}`);
    }
    let body: string | Uint8Array | undefined;
    if (options.json !== undefined) {
      headers.set("content-type", "application/json");
      body = JSON.stringify(options.json);
    } else if (options.body !== undefined) {
      headers.set("content-type", options.contentType ?? "application/octet-stream");
      body = options.body;
    }
    const response = await fetch(`${this.baseUrl}${path}`, {
      method,
      headers,
      ...(body === undefined ? {} : { body }),
      redirect: options.redirect ?? "follow",
      signal: AbortSignal.timeout(15_000),
    });
    const text = await response.text();
    return {
      status: response.status,
      headers: response.headers,
      text,
      body: parseBody(text, response.headers.get("content-type")),
    };
  }

  async binary(path: string, token: string, headers?: Readonly<Record<string, string>>): Promise<BinaryResponse> {
    const response = await fetch(`${this.baseUrl}${path}`, {
      headers: { ...headers, authorization: `Bearer ${token}` },
      signal: AbortSignal.timeout(15_000),
    });
    return { status: response.status, headers: response.headers, bytes: Buffer.from(await response.arrayBuffer()) };
  }

  get(path: string, options?: RequestOptions): Promise<HttpResponse> {
    return this.send("GET", path, options);
  }

  post(path: string, json: unknown, options: RequestOptions = {}): Promise<HttpResponse> {
    return this.send("POST", path, { ...options, json });
  }

  form(path: string, fields: Readonly<Record<string, string>>, options: RequestOptions = {}): Promise<HttpResponse> {
    return this.send("POST", path, {
      ...options,
      body: new URLSearchParams(fields).toString(),
      contentType: "application/x-www-form-urlencoded",
    });
  }

  delete(path: string, options?: RequestOptions): Promise<HttpResponse> {
    return this.send("DELETE", path, options);
  }

  raw(method: string, rawPath: string, token: string, body: string): Promise<HttpResponse> {
    const url = new URL(this.baseUrl);
    return new Promise((resolve, reject) => {
      const req = http.request(
        {
          host: url.hostname,
          port: url.port,
          method,
          path: rawPath,
          headers: {
            authorization: `Bearer ${token}`,
            "content-type": "text/plain",
            "content-length": Buffer.byteLength(body),
          },
          timeout: 15_000,
        },
        (res) => {
          const chunks: Buffer[] = [];
          res.on("data", (chunk: Buffer) => chunks.push(chunk));
          res.on("end", () => {
            const text = Buffer.concat(chunks).toString("utf8");
            const headers = new Headers();
            for (const [key, value] of Object.entries(res.headers)) {
              if (typeof value === "string") {
                headers.set(key, value);
              }
            }
            resolve({ status: res.statusCode ?? 0, headers, text, body: parseBody(text, headers.get("content-type")) });
          });
          res.on("error", reject);
        },
      );
      req.on("timeout", () => req.destroy(new Error(`raw ${method} ${rawPath} timed out`)));
      req.on("error", reject);
      req.end(body);
    });
  }
}

export function expectStatus(response: HttpResponse, expected: number, label: string): void {
  if (response.status !== expected) {
    fail(`${label}: expected HTTP ${expected} but got ${response.status} ${response.text.slice(0, 600)}`);
  }
}

export function expectJson(response: HttpResponse, expected: number, label: string): JsonObject {
  expectStatus(response, expected, label);
  return obj(response.body, `${label} body`);
}

export function expectJsonAny(response: HttpResponse, expected: number, label: string): unknown {
  expectStatus(response, expected, label);
  if (response.body === undefined) {
    fail(`${label}: expected JSON body but got content-type ${response.headers.get("content-type")} ${response.text.slice(0, 200)}`);
  }
  return response.body;
}
