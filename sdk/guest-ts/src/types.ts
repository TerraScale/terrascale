export type WireFormat = 1 | 2;

export const WIRE_JSON: WireFormat = 1;
export const WIRE_MSGPACK: WireFormat = 2;

export const FRAME_HEADER_SIZE = 8;
export const MAX_META_BYTES = 1024 * 1024;
export const MAX_META_DEPTH = 40;

export type JsonPrimitive = string | number | bigint | boolean | null;
export type JsonValue = JsonPrimitive | readonly JsonValue[] | { readonly [key: string]: JsonValue };
export type JsonObject = Record<string, unknown>;

export type HeaderPair = readonly [string, string];

export type HostFunctionName =
  | "ts_db"
  | "ts_files"
  | "ts_queues"
  | "ts_jobs"
  | "ts_auth"
  | "ts_secrets"
  | "ts_http_fetch"
  | "ts_crypto"
  | "ts_realtime"
  | "ts_log"
  | "ts_app_call"
  | "ts_telemetry";

export interface CallerMeta {
  readonly id: string;
  readonly email?: string | null;
}

export interface TenantMeta {
  readonly id: string;
  readonly externalId: string;
  readonly slug?: string | null;
}

export interface UploadMeta {
  readonly field: string;
  readonly fileName: string;
  readonly key: string;
  readonly bucket: string;
  readonly sizeBytes: number;
  readonly sha256: string;
  readonly contentType: string;
}

export interface RequestMeta {
  readonly instance?: InstanceMeta;
  readonly id: string;
  readonly method: string;
  readonly path: string;
  readonly query: string;
  readonly headers: readonly HeaderPair[];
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
  readonly sharedAssets?: Readonly<Record<string, string>>;
  readonly time: string;
}

export interface CookieSpec {
  readonly name: string;
  readonly value: string;
  readonly path?: string;
  readonly domain?: string;
  readonly maxAge?: number;
  readonly httpOnly?: boolean;
  readonly secure?: boolean;
  readonly sameSite?: "Lax" | "Strict" | "None";
}

export interface LiveWatchSpec {
  readonly database?: string;
  readonly collection: string;
  readonly where?: JsonObject;
}

export interface LiveDirective {
  readonly kind: "live";
  readonly watch?: readonly LiveWatchSpec[];
  readonly room?: string;
  readonly render: string;
  readonly state?: JsonObject;
  readonly share?: string;
  readonly signals?: JsonObject;
  readonly html?: string;
  readonly selector?: string;
}

export interface ProxyDirective {
  readonly kind: "proxy";
  readonly url: string;
  readonly method?: string;
  readonly headers?: readonly HeaderPair[];
  readonly secretHeaders?: readonly HeaderPair[];
  readonly transform?: string;
  readonly idleTimeoutMs?: number;
}

export interface SocketDirective {
  readonly kind: "socket";
  readonly room?: readonly string[];
  readonly state?: JsonObject;
  readonly subprotocol?: string;
}

export type ResponseDirective = LiveDirective | ProxyDirective | SocketDirective;

export interface ResponseMeta {
  readonly status: number;
  readonly headers?: readonly HeaderPair[];
  readonly cookies?: readonly CookieSpec[];
  readonly directive?: ResponseDirective;
}

export interface CronInput {
  readonly tenant?: TenantMeta | null;
  readonly instance?: InstanceMeta;
  readonly name: string;
  readonly scheduledAt: string;
  readonly attempt: number;
}

export interface QueueMessageInput<T = unknown> {
  readonly tenant?: TenantMeta | null;
  readonly instance?: InstanceMeta;
  readonly queue: string;
  readonly id: string;
  readonly attempt: number;
  readonly payload: T;
}

export interface JobInput<T = unknown> {
  readonly tenant?: TenantMeta | null;
  readonly dueAt?: string;
  readonly instance?: InstanceMeta;
  readonly id?: string;
  readonly export?: string;
  readonly attempt?: number;
  readonly payload: T;
}

export interface PaymentQuoteInput {
  readonly instance?: InstanceMeta;
  readonly reference: string;
  readonly page: string;
  readonly user: CallerMeta;
  readonly tenant: TenantMeta | null;
}

export interface PaymentQuote {
  readonly reference: string;
  readonly amount: number;
  readonly currency: string;
  readonly title: string;
  readonly language?: "pt-BR" | "en";
}

export interface PaymentConfirmInput {
  readonly tenant?: TenantMeta | null;
  readonly instance?: InstanceMeta;
  readonly reference: string;
  readonly receipt: string;
  readonly amount: number;
  readonly currency: string;
  readonly mode: string;
  readonly userId: string;
  readonly page: string;
  readonly invocationId: string;
}

export type PaymentConfirmOutcome =
  | { readonly accepted: true }
  | { readonly accepted: false; readonly status?: number };

export interface LiveChange {
  readonly database?: string;
  readonly collection: string;
  readonly id: string;
  readonly op: string;
}

export interface LiveMessage {
  readonly event: string;
  readonly data?: unknown;
}

export interface LiveRenderInput<S extends JsonObject = JsonObject> {
  readonly room?: string;
  readonly instance?: InstanceMeta;
  readonly event: "change" | "message";
  readonly changes?: readonly LiveChange[];
  readonly message?: LiveMessage;
  readonly state?: S;
  readonly user: CallerMeta | null;
  readonly tenant: TenantMeta | null;
  readonly path: string;
  readonly query: string;
  readonly version: string;
}

export type LiveRenderEvent =
  | {
      readonly type: "elements";
      readonly html: string;
      readonly selector?: string;
      readonly mode?: string;
    }
  | {
      readonly type: "signals";
      readonly signals: JsonObject;
    }
  | {
      readonly type: "event";
      readonly name: string;
      readonly data?: unknown;
    }
  | {
      readonly type: "redirect";
      readonly url: string;
    }
  | {
      readonly type: "close";
    };

export interface LiveRenderOutput<S extends JsonObject = JsonObject> {
  readonly events: readonly LiveRenderEvent[];
  readonly state?: S;
}

export interface ProxyTransformInput<S extends JsonObject = JsonObject> {
  readonly instance?: InstanceMeta;
  readonly event: string;
  readonly data: string;
  readonly index: number;
  readonly state?: S;
}

export interface ProxyTransformEvent {
  readonly event?: string;
  readonly data: string;
}

export interface ProxyTransformOutput<S extends JsonObject = JsonObject> {
  readonly events: readonly ProxyTransformEvent[];
  readonly state?: S;
  readonly done?: boolean;
}

export interface SocketMessageInput<S extends JsonObject = JsonObject> {
  readonly instance?: InstanceMeta;
  readonly connection: string;
  readonly rooms: readonly string[];
  readonly state?: S;
  readonly user: CallerMeta | null;
  readonly tenant: TenantMeta | null;
  readonly binary: boolean;
}

export interface SocketCloseInput<S extends JsonObject = JsonObject> {
  readonly instance?: InstanceMeta;
  readonly connection: string;
  readonly rooms: readonly string[];
  readonly state?: S;
  readonly code: number;
}

export type SocketAction =
  | { readonly type: "send"; readonly connection?: string; readonly data?: string; readonly dataIndex?: number }
  | { readonly type: "broadcast"; readonly room: string; readonly exceptSelf?: boolean; readonly data?: string; readonly dataIndex?: number }
  | { readonly type: "join"; readonly room: string }
  | { readonly type: "leave"; readonly room: string }
  | { readonly type: "close"; readonly code?: number; readonly reason?: string };

export interface SocketOutput<S extends JsonObject = JsonObject> {
  readonly actions: readonly SocketAction[];
  readonly state?: S;
  readonly parts?: readonly number[];
}

export interface Doc<T = JsonObject> {
  readonly id: string;
  readonly createdAt: string;
  readonly updatedAt: string;
  readonly data: T;
}

export interface InstanceMeta {
  readonly id: string;
  readonly calls: number;
  readonly startedAt: string;
  readonly key?: string;
}
