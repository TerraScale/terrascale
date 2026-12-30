import { parseJson, stringifyJson } from "./numbers.ts";
import { isSafeHtml, type SafeHtml } from "./html.ts";
import { GuestHeaders } from "./polyfills.ts";
import { err, hostError, ok, type HostError, type Result } from "./result.ts";
import type {
  CallerMeta,
  CookieSpec,
  HeaderPair,
  RequestMeta,
  ResponseDirective,
  ResponseMeta,
  TenantMeta,
  UploadMeta,
} from "./types.ts";

const textEncoder = new TextEncoder();
const textDecoder = new TextDecoder("utf-8", { fatal: false });
const emptyBytes = new Uint8Array(0);

export class GuestRequest {
  readonly raw: RequestMeta;
  readonly id: string;
  readonly method: string;
  readonly path: string;
  readonly query: string;
  readonly url: string;
  readonly headers: GuestHeaders;
  readonly cookies: Readonly<Record<string, string>>;
  readonly host: string;
  readonly scheme: string;
  readonly mount: string;
  readonly ip: string;
  readonly app: string;
  readonly version: string;
  readonly tenant: TenantMeta | null;
  readonly user: CallerMeta | null;
  readonly uploads: readonly UploadMeta[];
  readonly fields: Readonly<Record<string, string>>;
  readonly sharedAssets: Readonly<Record<string, string>>;
  readonly time: string;
  private readonly bodyBytes: Uint8Array;
  private readonly params: Record<string, string>;
  private parsedSearch: URLSearchParams | undefined;

  constructor(meta: RequestMeta, body: Uint8Array, params: Record<string, string> = {}) {
    this.raw = meta;
    this.id = meta.id;
    this.method = meta.method.toUpperCase();
    this.path = meta.path;
    this.query = meta.query;
    const prefix = meta.mount && meta.mount !== "/" ? meta.mount : "";
    const qs = meta.query ? `?${meta.query}` : "";
    this.url = `${meta.scheme}://${meta.host}${prefix}${meta.path}${qs}`;
    this.headers = new GuestHeaders(meta.headers);
    this.cookies = meta.cookies;
    this.host = meta.host;
    this.scheme = meta.scheme;
    this.mount = meta.mount;
    this.ip = meta.ip;
    this.app = meta.app;
    this.version = meta.version;
    this.tenant = meta.tenant;
    this.user = meta.user;
    this.uploads = meta.uploads;
    this.fields = meta.fields;
    this.sharedAssets = meta.sharedAssets ?? {};
    this.time = meta.time;
    this.bodyBytes = body;
    this.params = params;
  }

  param(name: string): string | undefined;
  param(): Record<string, string>;
  param(name?: string): string | undefined | Record<string, string> {
    if (name === undefined) {
      return { ...this.params };
    }
    return this.params[name];
  }

  setParams(params: Record<string, string>): void {
    for (const key of Object.keys(params)) {
      const value = params[key];
      if (value !== undefined) {
        this.params[key] = value;
      }
    }
  }

  header(name: string): string | null {
    return this.headers.get(name);
  }

  cookie(name: string): string | undefined {
    return this.cookies[name];
  }

  formValue(name: string): string | null {
    if (Object.hasOwn(this.fields, name)) return this.fields[name] ?? null;
    const contentType = this.header("content-type")?.split(";")[0]?.trim().toLowerCase();
    if (contentType !== "application/x-www-form-urlencoded") return null;
    return new URLSearchParams(this.text()).get(name);
  }

  private searchParams(): URLSearchParams {
    if (!this.parsedSearch) {
      this.parsedSearch = new URLSearchParams(this.query);
    }
    return this.parsedSearch;
  }

  queryParam(name: string): string | null {
    return this.searchParams().get(name);
  }

  queries(name: string): string[] {
    return this.searchParams().getAll(name);
  }

  bytes(): Uint8Array {
    return this.bodyBytes;
  }

  arrayBuffer(): ArrayBuffer {
    return this.bodyBytes.slice().buffer;
  }

  text(): string {
    return textDecoder.decode(this.bodyBytes);
  }

  json<T = unknown>(): Result<T, HostError> {
    if (this.bodyBytes.length === 0) {
      return err(hostError("invalid_request", "Request body is empty."));
    }
    try {
      return ok(parseJson(textDecoder.decode(this.bodyBytes)) as T);
    } catch {
      return err(hostError("invalid_request", "Request body is not valid JSON."));
    }
  }

  toRequest(): Request {
    return new Request(this.url, {
      method: this.method,
      headers: this.headers.entries(),
      body: this.method === "GET" || this.method === "HEAD" ? undefined : this.bodyBytes,
    });
  }
}

export interface GuestResponseInit {
  readonly status?: number;
  readonly headers?: GuestHeaders | readonly HeaderPair[] | Readonly<Record<string, string>> | undefined;
  readonly cookies?: readonly CookieSpec[] | undefined;
  readonly directive?: ResponseDirective | undefined;
}

export class GuestResponse {
  readonly status: number;
  readonly headers: GuestHeaders;
  readonly cookies: readonly CookieSpec[];
  readonly directive: ResponseDirective | undefined;
  readonly body: Uint8Array;

  constructor(body: Uint8Array = emptyBytes, init: GuestResponseInit = {}) {
    this.status = init.status ?? 200;
    this.headers = new GuestHeaders(init.headers);
    this.cookies = init.cookies ? [...init.cookies] : [];
    this.directive = init.directive;
    this.body = body;
  }

  get ok(): boolean {
    return this.status >= 200 && this.status < 300;
  }

  text(): string {
    return textDecoder.decode(this.body);
  }

  toMeta(): ResponseMeta {
    const meta: {
      status: number;
      headers?: readonly HeaderPair[];
      cookies?: readonly CookieSpec[];
      directive?: ResponseDirective;
    } = {
      status: this.status,
    };
    const headerEntries = this.headers.entries();
    if (headerEntries.length > 0) {
      meta.headers = headerEntries;
    }
    if (this.cookies.length > 0) {
      meta.cookies = this.cookies;
    }
    if (this.directive !== undefined) {
      meta.directive = this.directive;
    }
    return meta;
  }

  static text(content: string, status = 200, headers?: GuestResponseInit["headers"]): GuestResponse {
    const res = new GuestResponse(textEncoder.encode(content), { status, headers });
    if (!res.headers.has("content-type")) {
      res.headers.set("content-type", "text/plain; charset=utf-8");
    }
    return res;
  }

  static html(
    content: string | SafeHtml,
    status = 200,
    headers?: GuestResponseInit["headers"],
  ): GuestResponse {
    const text = isSafeHtml(content) ? content.value : content;
    const res = new GuestResponse(textEncoder.encode(text), { status, headers });
    if (!res.headers.has("content-type")) {
      res.headers.set("content-type", "text/html; charset=utf-8");
    }
    return res;
  }

  static json(data: unknown, status = 200, headers?: GuestResponseInit["headers"]): GuestResponse {
    const res = new GuestResponse(textEncoder.encode(stringifyJson(data)), { status, headers });
    if (!res.headers.has("content-type")) {
      res.headers.set("content-type", "application/json; charset=utf-8");
    }
    return res;
  }

  static bytes(
    data: Uint8Array,
    contentType = "application/octet-stream",
    status = 200,
    headers?: GuestResponseInit["headers"],
  ): GuestResponse {
    const res = new GuestResponse(data, { status, headers });
    if (!res.headers.has("content-type")) {
      res.headers.set("content-type", contentType);
    }
    return res;
  }

  static redirect(location: string, status = 302, headers?: GuestResponseInit["headers"]): GuestResponse {
    const res = new GuestResponse(emptyBytes, { status, headers });
    res.headers.set("location", location);
    return res;
  }

  static directive(
    directive: ResponseDirective,
    body: Uint8Array | string = emptyBytes,
    headers?: GuestResponseInit["headers"],
  ): GuestResponse {
    const bytes = typeof body === "string" ? textEncoder.encode(body) : body;
    return new GuestResponse(bytes, { status: 200, headers, directive });
  }
}

export function normalizeResponse(value: GuestResponse | Response): GuestResponse {
  if (value instanceof GuestResponse) {
    return value;
  }
  const status = typeof value.status === "number" ? value.status : 200;
  const headers = new GuestHeaders();
  const rawHeaders = (value as unknown as { headers?: unknown }).headers;
  if (rawHeaders instanceof GuestHeaders) {
    for (const [k, v] of rawHeaders.entries()) {
      headers.append(k, v);
    }
  } else if (rawHeaders && typeof (rawHeaders as Headers).entries === "function") {
    for (const [k, v] of (rawHeaders as Headers).entries()) {
      headers.append(k, v);
    }
  }
  const body = (value as unknown as { _body?: unknown; body?: unknown })._body;
  if (typeof body === "string") {
    return new GuestResponse(textEncoder.encode(body), { status, headers });
  }
  if (body instanceof Uint8Array) {
    return new GuestResponse(body, { status, headers });
  }
  if (body instanceof ArrayBuffer) {
    return new GuestResponse(new Uint8Array(body), { status, headers });
  }
  return new GuestResponse(emptyBytes, { status, headers });
}
