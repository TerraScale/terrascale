import { createAppsClient, type AppsClient } from "./clients/apps.ts";
import { createAuthClient, type AuthClient } from "./clients/auth.ts";
import { createCryptoClient, type CryptoClient } from "./clients/crypto.ts";
import { createDbClient, type DbClient } from "./clients/db.ts";
import { createHttpFetchClient, type HttpFetchClient } from "./clients/fetch.ts";
import { createFilesClient, type FilesClient } from "./clients/files.ts";
import { createJobsClient, type JobsClient } from "./clients/jobs.ts";
import { createLogClient, type LogClient } from "./clients/log.ts";
import { createQueuesClient, type QueuesClient } from "./clients/queues.ts";
import { createRealtimeClient, type RealtimeClient } from "./clients/realtime.ts";
import { createSecretsClient, type SecretsClient } from "./clients/secrets.ts";
import { createTelemetryClient, telemetryScript, type TelemetryClient, type TelemetryScriptOptions } from "./telemetry.ts";
import { sharedAsset } from "./describe.ts";
import {
  buildLiveDirective,
  buildProxyDirective,
  buildSocketDirective,
  type LiveOptions,
  type ProxyOptions,
  type SocketOptions,
} from "./directives.ts";
import type { SafeHtml } from "./html.ts";
import { GuestRequest, GuestResponse } from "./http.ts";
import { GuestHeaders } from "./polyfills.ts";
import type { CookieSpec, HeaderPair, JsonObject, RequestMeta } from "./types.ts";

export interface GuestEnv {
  readonly db: DbClient;
  readonly files: FilesClient;
  readonly queues: QueuesClient;
  readonly jobs: JobsClient;
  readonly auth: AuthClient;
  readonly secrets: SecretsClient;
  readonly http: HttpFetchClient;
  readonly crypto: CryptoClient;
  readonly realtime: RealtimeClient;
  readonly log: LogClient;
  readonly apps: AppsClient;
  readonly telemetry: TelemetryClient;
}

export function createEnv(): GuestEnv {
  let db: DbClient | undefined;
  let files: FilesClient | undefined;
  let queues: QueuesClient | undefined;
  let jobs: JobsClient | undefined;
  let auth: AuthClient | undefined;
  let secrets: SecretsClient | undefined;
  let http: HttpFetchClient | undefined;
  let cryptoClient: CryptoClient | undefined;
  let realtime: RealtimeClient | undefined;
  let log: LogClient | undefined;
  let apps: AppsClient | undefined;
  let telemetry: TelemetryClient | undefined;
  return {
    get db() {
      return (db ??= createDbClient());
    },
    get files() {
      return (files ??= createFilesClient());
    },
    get queues() {
      return (queues ??= createQueuesClient());
    },
    get jobs() {
      return (jobs ??= createJobsClient());
    },
    get auth() {
      return (auth ??= createAuthClient());
    },
    get secrets() {
      return (secrets ??= createSecretsClient());
    },
    get http() {
      return (http ??= createHttpFetchClient());
    },
    get crypto() {
      return (cryptoClient ??= createCryptoClient());
    },
    get realtime() {
      return (realtime ??= createRealtimeClient());
    },
    get log() {
      return (log ??= createLogClient());
    },
    get apps() {
      return (apps ??= createAppsClient());
    },
    get telemetry() {
      return (telemetry ??= createTelemetryClient());
    },
  };
}

export type ContextResponse = GuestResponse | Response;

export class Context<V extends JsonObject = JsonObject> {
  readonly req: GuestRequest;
  readonly env: GuestEnv;
  readonly raw: RequestMeta;
  private statusCode = 200;
  private readonly resHeaders = new GuestHeaders();
  private readonly resCookies: CookieSpec[] = [];
  private readonly vars = new Map<string, unknown>();

  constructor(req: GuestRequest, env: GuestEnv) {
    this.req = req;
    this.env = env;
    this.raw = req.raw;
  }

  status(code: number): this {
    this.statusCode = code;
    return this;
  }

  cachePublic(seconds: number, tags: readonly string[] = []): this {
    if (!Number.isSafeInteger(seconds) || seconds < 0) throw new RangeError("Use a non-negative cache lifetime in seconds");
    this.header("Cache-Control", "public, s-maxage=" + seconds);
    if (tags.length) this.header("X-TS-Cache-Tags", tags.join(","));
    return this;
  }

  header(name: string, value: string, options?: { readonly append?: boolean }): this {
    if (options?.append) {
      this.resHeaders.append(name, value);
    } else {
      this.resHeaders.set(name, value);
    }
    return this;
  }

  cookie(name: string, value: string, options?: Omit<CookieSpec, "name" | "value">): this {
    this.resCookies.push({ name, value, ...options });
    return this;
  }

  set<K extends keyof V & string>(key: K, value: V[K]): void {
    this.vars.set(key, value);
  }

  get<K extends keyof V & string>(key: K): V[K] | undefined {
    return this.vars.get(key) as V[K] | undefined;
  }

  private finalize(res: GuestResponse): GuestResponse {
    const merged = new GuestHeaders(this.resHeaders);
    for (const [k, v] of res.headers.entries()) {
      merged.set(k, v);
    }
    return new GuestResponse(res.body, {
      status: res.status,
      headers: merged,
      cookies: [...this.resCookies, ...res.cookies],
      directive: res.directive,
    });
  }

  text(
    content: string,
    status?: number,
    headers?: readonly HeaderPair[] | Readonly<Record<string, string>>,
  ): GuestResponse {
    return this.finalize(GuestResponse.text(content, status ?? this.statusCode, headers));
  }

  html(
    content: string | SafeHtml,
    status?: number,
    headers?: readonly HeaderPair[] | Readonly<Record<string, string>>,
  ): GuestResponse {
    return this.finalize(GuestResponse.html(content, status ?? this.statusCode, headers));
  }

  json(
    data: unknown,
    status?: number,
    headers?: readonly HeaderPair[] | Readonly<Record<string, string>>,
  ): GuestResponse {
    return this.finalize(GuestResponse.json(data, status ?? this.statusCode, headers));
  }

  bytes(
    data: Uint8Array,
    contentType = "application/octet-stream",
    status?: number,
    headers?: readonly HeaderPair[] | Readonly<Record<string, string>>,
  ): GuestResponse {
    return this.finalize(GuestResponse.bytes(data, contentType, status ?? this.statusCode, headers));
  }

  body(
    data: Uint8Array | string,
    status?: number,
    headers?: readonly HeaderPair[] | Readonly<Record<string, string>>,
  ): GuestResponse {
    const payload = typeof data === "string" ? new TextEncoder().encode(data) : data;
    return this.finalize(new GuestResponse(payload, { status: status ?? this.statusCode, headers }));
  }

  redirect(location: string, status = 302): GuestResponse {
    return this.finalize(GuestResponse.redirect(location, status));
  }

  notFound(): GuestResponse {
    return this.finalize(GuestResponse.text("Not Found", 404));
  }

  live(options: LiveOptions): GuestResponse {
    return this.finalize(GuestResponse.directive(buildLiveDirective(options)));
  }

  proxy(options: ProxyOptions, body?: Uint8Array | string): GuestResponse {
    return this.finalize(GuestResponse.directive(buildProxyDirective(options), body));
  }

  socket(options: SocketOptions = {}): GuestResponse {
    return this.finalize(GuestResponse.directive(buildSocketDirective(options)));
  }

  sharedAsset(bundle: string, file: string): string | undefined {
    return sharedAsset(this.req.sharedAssets, bundle, file);
  }

  telemetryScript(options?: TelemetryScriptOptions): SafeHtml {
    return telemetryScript(options);
  }
}
