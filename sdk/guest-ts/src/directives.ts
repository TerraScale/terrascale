import { isSafeHtml, type SafeHtml } from "./html.ts";
import type {
  HeaderPair,
  JsonObject,
  LiveDirective,
  LiveWatchSpec,
  ProxyDirective,
  SocketAction,
  SocketDirective,
} from "./types.ts";

export interface LiveOptions {
  readonly watch?: readonly LiveWatchSpec[];
  readonly room?: string;
  readonly render: string;
  readonly state?: JsonObject;
  readonly share?: string;
  readonly signals?: JsonObject;
  readonly html?: string | SafeHtml;
  readonly selector?: string;
}

export function buildLiveDirective(options: LiveOptions): LiveDirective {
  const directive: {
    kind: "live";
    render: string;
    watch?: readonly LiveWatchSpec[];
    room?: string;
    state?: JsonObject;
    share?: string;
    signals?: JsonObject;
    html?: string;
    selector?: string;
  } = {
    kind: "live",
    render: options.render,
  };
  if (options.watch !== undefined) directive.watch = options.watch;
  if (options.room !== undefined) directive.room = options.room;
  if (options.state !== undefined) directive.state = options.state;
  if (options.share !== undefined) directive.share = options.share;
  if (options.signals !== undefined) directive.signals = options.signals;
  if (options.html !== undefined) {
    directive.html = isSafeHtml(options.html) ? options.html.value : options.html;
  }
  if (options.selector !== undefined) directive.selector = options.selector;
  return directive;
}

export interface ProxyOptions {
  readonly url: string;
  readonly method?: string;
  readonly headers?: readonly HeaderPair[] | Readonly<Record<string, string>>;
  readonly secretHeaders?: readonly HeaderPair[] | Readonly<Record<string, string>>;
  readonly transform?: string;
  readonly idleTimeoutMs?: number;
}

function normalizePairs(
  input: readonly HeaderPair[] | Readonly<Record<string, string>> | undefined,
): HeaderPair[] | undefined {
  if (!input) {
    return undefined;
  }
  if (Array.isArray(input)) {
    return [...(input as readonly HeaderPair[])];
  }
  const out: HeaderPair[] = [];
  const rec = input as Readonly<Record<string, string>>;
  for (const key of Object.keys(rec)) {
    const val = rec[key];
    if (val !== undefined) {
      out.push([key, val]);
    }
  }
  return out;
}

export function buildProxyDirective(options: ProxyOptions): ProxyDirective {
  const directive: {
    kind: "proxy";
    url: string;
    method?: string;
    headers?: readonly HeaderPair[];
    secretHeaders?: readonly HeaderPair[];
    transform?: string;
    idleTimeoutMs?: number;
  } = {
    kind: "proxy",
    url: options.url,
  };
  if (options.method !== undefined) directive.method = options.method;
  const headers = normalizePairs(options.headers);
  if (headers !== undefined) directive.headers = headers;
  const secretHeaders = normalizePairs(options.secretHeaders);
  if (secretHeaders !== undefined) directive.secretHeaders = secretHeaders;
  if (options.transform !== undefined) directive.transform = options.transform;
  if (options.idleTimeoutMs !== undefined) directive.idleTimeoutMs = options.idleTimeoutMs;
  return directive;
}

export interface SocketOptions {
  readonly room?: readonly string[];
  readonly state?: JsonObject;
  readonly subprotocol?: string;
}

export function buildSocketDirective(options: SocketOptions = {}): SocketDirective {
  const directive: {
    kind: "socket";
    room?: readonly string[];
    state?: JsonObject;
    subprotocol?: string;
  } = {
    kind: "socket",
  };
  if (options.room !== undefined) directive.room = options.room;
  if (options.state !== undefined) directive.state = options.state;
  if (options.subprotocol !== undefined) directive.subprotocol = options.subprotocol;
  return directive;
}

export const socketActions = {
  send(data: string, connection?: string): SocketAction {
    if (connection !== undefined) {
      return { type: "send", connection, data };
    }
    return { type: "send", data };
  },
  sendBinary(dataIndex: number, connection?: string): SocketAction {
    if (connection !== undefined) {
      return { type: "send", connection, dataIndex };
    }
    return { type: "send", dataIndex };
  },
  broadcast(room: string, data: string, exceptSelf?: boolean): SocketAction {
    if (exceptSelf !== undefined) {
      return { type: "broadcast", room, data, exceptSelf };
    }
    return { type: "broadcast", room, data };
  },
  broadcastBinary(room: string, dataIndex: number, exceptSelf?: boolean): SocketAction {
    if (exceptSelf !== undefined) {
      return { type: "broadcast", room, dataIndex, exceptSelf };
    }
    return { type: "broadcast", room, dataIndex };
  },
  join(room: string): SocketAction {
    return { type: "join", room };
  },
  leave(room: string): SocketAction {
    return { type: "leave", room };
  },
  close(code?: number, reason?: string): SocketAction {
    const action: { type: "close"; code?: number; reason?: string } = { type: "close" };
    if (code !== undefined) action.code = code;
    if (reason !== undefined) action.reason = reason;
    return action;
  },
};

export function packSocketParts(chunks: readonly Uint8Array[]): {
  readonly parts: readonly number[];
  readonly body: Uint8Array;
} {
  let total = 0;
  const parts: number[] = new Array(chunks.length);
  for (let i = 0; i < chunks.length; i++) {
    const len = chunks[i]!.length;
    parts[i] = len;
    total += len;
  }
  const body = new Uint8Array(total);
  let offset = 0;
  for (let i = 0; i < chunks.length; i++) {
    const chunk = chunks[i]!;
    body.set(chunk, offset);
    offset += chunk.length;
  }
  return { parts, body };
}
