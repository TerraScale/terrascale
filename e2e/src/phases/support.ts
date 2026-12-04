import { randomUUID } from "node:crypto";
import nodeHttp from "node:http";
import { arr, equal, obj, ok, str, type JsonObject } from "../assert.ts";
import { expectJson, type HttpClient, type HttpResponse } from "../http.ts";

export type FreshUser = {
  readonly token: string;
  readonly id: string;
  readonly email: string;
  readonly password: string;
  readonly address: string;
};

export type Doc = {
  readonly id: string;
  readonly updatedAt: string;
  readonly data: JsonObject;
};

let addressCounter = 0;

export const uniqueAddress = (): string => {
  addressCounter += 1;
  return `203.0.113.${(addressCounter % 250) + 1}`;
};

export const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

export async function freshUser(http: HttpClient, label: string): Promise<FreshUser> {
  const email = `${label}-${randomUUID().slice(0, 8)}@example.com`;
  const password = "correct-horse-battery-staple";
  const address = uniqueAddress();
  const res = await http.post("/auth/register", { email, password, name: `${label} runner` }, { headers: { "x-forwarded-for": address } });
  const body = expectJson(res, 201, `POST /auth/register ${label}`);
  return {
    token: str(body["token"], `${label}.token`),
    id: str(obj(body["user"], `${label}.user`)["id"], `${label}.user.id`),
    email,
    password,
    address,
  };
}

export async function createProject(http: HttpClient, token: string, name: string): Promise<string> {
  const body = expectJson(await http.post("/projects", { name }, { token }), 201, `POST /projects ${name}`);
  return str(body["id"], `${name}.id`);
}

export async function createKey(http: HttpClient, token: string, projectId: string, name: string, scopes?: readonly string[]): Promise<{ id: string; secret: string }> {
  const payload = scopes === undefined ? { name } : { name, scopes };
  const body = expectJson(await http.post(`/projects/${projectId}/keys`, payload, { token }), 201, `POST keys ${name}`);
  const key = obj(body["key"], `${name}.key`);
  if (scopes !== undefined) {
    equal(key["scopes"], scopes, `${name}.scopes`);
  }
  return { id: str(key["id"], `${name}.key.id`), secret: str(body["secret"], `${name}.secret`) };
}

export function expectError(res: HttpResponse, status: number, code: string, label: string): JsonObject {
  const body = expectJson(res, status, label);
  equal(body["code"], code, `${label} code`);
  str(body["message"], `${label} message`);
  const requestId = str(body["requestId"], `${label} requestId`);
  equal(requestId, res.headers.get("x-request-id"), `${label} requestId vs X-Request-ID`);
  return body;
}

export function expectClientError(res: HttpResponse, label: string): JsonObject {
  ok(res.status === 400, `${label}: expected HTTP 400 but got ${res.status} ${res.text.slice(0, 400)}`);
  const body = obj(res.body, `${label} body`);
  str(body["code"], `${label} code`);
  str(body["message"], `${label} message`);
  equal(str(body["requestId"], `${label} requestId`), res.headers.get("x-request-id"), `${label} requestId vs X-Request-ID`);
  return body;
}

export const toDoc = (value: unknown, label: string): Doc => {
  const doc = obj(value, label);
  return {
    id: str(doc["id"], `${label}.id`),
    updatedAt: str(doc["updatedAt"], `${label}.updatedAt`),
    data: obj(doc["data"], `${label}.data`),
  };
};

export const itemIds = (body: JsonObject, key: string, label: string): string[] =>
  arr(body[key], `${label}.${key}`).map((item, i) => str(obj(item, `${label}.${key}[${i}]`)["id"], `${label}.${key}[${i}].id`));

export async function pageThrough(
  http: HttpClient,
  path: string,
  token: string,
  idKey: string,
  label: string,
): Promise<string[]> {
  const seen: string[] = [];
  let cursor: string | undefined;
  for (let page = 0; page < 50; page += 1) {
    const separator = path.includes("?") ? "&" : "?";
    const url = `${path}${separator}limit=1${cursor === undefined ? "" : `&cursor=${encodeURIComponent(cursor)}`}`;
    const body = expectJson(await http.get(url, { token }), 200, `${label} page ${page}`);
    const items = arr(body["items"], `${label} page ${page} items`);
    ok(items.length <= 1, `${label} page ${page} must hold at most 1 item, got ${items.length}`);
    for (const [i, item] of items.entries()) {
      seen.push(str(obj(item, `${label} page ${page}[${i}]`)[idKey], `${label} page ${page}[${i}].${idKey}`));
    }
    const next = body["nextCursor"];
    if (next === undefined || next === null) {
      return seen;
    }
    cursor = str(next, `${label} page ${page} nextCursor`);
  }
  throw new Error(`${label}: pagination did not terminate after 50 pages`);
}

export class DbClient {
  readonly #http: HttpClient;
  readonly token: string;
  readonly base: string;

  constructor(http: HttpClient, token: string, base: string) {
    this.#http = http;
    this.token = token;
    this.base = base;
  }

  get(path: string, headers?: Readonly<Record<string, string>>): Promise<HttpResponse> {
    return this.#http.get(`${this.base}${path}`, { token: this.token, ...(headers === undefined ? {} : { headers }) });
  }

  post(path: string, json: unknown): Promise<HttpResponse> {
    return this.#http.post(`${this.base}${path}`, json, { token: this.token });
  }

  patch(path: string, json: unknown, headers?: Readonly<Record<string, string>>): Promise<HttpResponse> {
    return this.#http.send("PATCH", `${this.base}${path}`, { token: this.token, json, ...(headers === undefined ? {} : { headers }) });
  }

  delete(path: string, headers?: Readonly<Record<string, string>>): Promise<HttpResponse> {
    return this.#http.delete(`${this.base}${path}`, { token: this.token, ...(headers === undefined ? {} : { headers }) });
  }

  async collection(definition: JsonObject): Promise<JsonObject> {
    const name = str(definition["name"], "collection name");
    return expectJson(await this.post("/collections", definition), 201, `POST collections ${name}`);
  }

  async insert(collection: string, data: JsonObject): Promise<Doc> {
    return toDoc(expectJson(await this.post(`/collections/${collection}/documents`, data), 201, `POST ${collection}/documents ${String(data["id"] ?? "")}`), `${collection} insert`);
  }

  async query(collection: string, request: JsonObject): Promise<{ items: Doc[]; total: number; nextCursor: unknown }> {
    const body = expectJson(await this.post(`/collections/${collection}/query`, request), 200, `POST ${collection}/query`);
    return {
      items: arr(body["items"], `${collection} query.items`).map((item, i) => toDoc(item, `${collection} query[${i}]`)),
      total: Number(body["total"]),
      nextCursor: body["nextCursor"],
    };
  }

  async ids(collection: string, request: JsonObject): Promise<string[]> {
    return (await this.query(collection, request)).items.map((d) => d.id);
  }
}

export function sendOversized(
  baseUrl: string,
  method: string,
  path: string,
  headers: Readonly<Record<string, string>>,
  body: Buffer,
): Promise<HttpResponse> {
  const url = new URL(baseUrl);
  return new Promise((resolve, reject) => {
    let settled = false;
    const req = nodeHttp.request({
      host: url.hostname,
      port: url.port,
      method,
      path,
      headers: { ...headers, "content-length": String(body.length), expect: "100-continue" },
      timeout: 15_000,
    });
    req.on("continue", () => req.end(body));
    req.on("response", (res) => {
      const chunks: Buffer[] = [];
      res.on("data", (chunk: Buffer) => chunks.push(chunk));
      res.on("end", () => {
        settled = true;
        const text = Buffer.concat(chunks).toString("utf8");
        const responseHeaders = new Headers();
        for (const [key, value] of Object.entries(res.headers)) {
          if (typeof value === "string") {
            responseHeaders.set(key, value);
          }
        }
        let parsed: unknown;
        try {
          parsed = text.length > 0 ? JSON.parse(text) : undefined;
        } catch {
          parsed = undefined;
        }
        resolve({ status: res.statusCode ?? 0, headers: responseHeaders, text, body: parsed });
        req.destroy();
      });
    });
    req.on("timeout", () => req.destroy(new Error(`${method} ${path} timed out`)));
    req.on("error", (error) => {
      if (!settled) {
        reject(error);
      }
    });
    req.flushHeaders();
  });
}
