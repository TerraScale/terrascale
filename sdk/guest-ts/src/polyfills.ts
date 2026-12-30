import { parseJson } from "./numbers.ts";
import type { HeaderPair } from "./types.ts";

const textEncoder = new TextEncoder();
const textDecoder = new TextDecoder("utf-8", { fatal: false });

export class GuestHeaders {
  private readonly entriesList: [string, string][] = [];

  constructor(init?: GuestHeaders | readonly HeaderPair[] | Readonly<Record<string, string>>) {
    if (!init) {
      return;
    }
    if (init instanceof GuestHeaders) {
      for (const pair of init.entriesList) {
        this.entriesList.push([pair[0], pair[1]]);
      }
      return;
    }
    if (Array.isArray(init)) {
      for (const entry of init) {
        const pair = entry as HeaderPair;
        this.entriesList.push([pair[0].toLowerCase(), pair[1]]);
      }
      return;
    }
    const record = init as Readonly<Record<string, string>>;
    for (const key of Object.keys(record)) {
      const value = record[key];
      if (value !== undefined) {
        this.entriesList.push([key.toLowerCase(), value]);
      }
    }
  }

  get(name: string): string | null {
    const target = name.toLowerCase();
    const values: string[] = [];
    for (const [k, v] of this.entriesList) {
      if (k === target) {
        values.push(v);
      }
    }
    return values.length === 0 ? null : values.join(", ");
  }

  getAll(name: string): string[] {
    const target = name.toLowerCase();
    const values: string[] = [];
    for (const [k, v] of this.entriesList) {
      if (k === target) {
        values.push(v);
      }
    }
    return values;
  }

  has(name: string): boolean {
    const target = name.toLowerCase();
    for (const [k] of this.entriesList) {
      if (k === target) {
        return true;
      }
    }
    return false;
  }

  set(name: string, value: string): void {
    const target = name.toLowerCase();
    this.delete(target);
    this.entriesList.push([target, value]);
  }

  append(name: string, value: string): void {
    this.entriesList.push([name.toLowerCase(), value]);
  }

  delete(name: string): void {
    const target = name.toLowerCase();
    for (let i = this.entriesList.length - 1; i >= 0; i--) {
      if (this.entriesList[i]?.[0] === target) {
        this.entriesList.splice(i, 1);
      }
    }
  }

  entries(): HeaderPair[] {
    return this.entriesList.map(([k, v]) => [k, v] as const);
  }

  toRecord(): Record<string, string> {
    const out: Record<string, string> = {};
    for (const [k, v] of this.entriesList) {
      const prev = out[k];
      out[k] = prev === undefined ? v : `${prev}, ${v}`;
    }
    return out;
  }

  forEach(callback: (value: string, key: string) => void): void {
    for (const [k, v] of this.entriesList) {
      callback(v, k);
    }
  }

  [Symbol.iterator](): IterableIterator<HeaderPair> {
    return this.entries()[Symbol.iterator]();
  }
}

export class GuestAbortSignal {
  aborted = false;
  reason: unknown = undefined;
  private readonly listeners: (() => void)[] = [];

  addEventListener(type: string, listener: () => void): void {
    if (type !== "abort") {
      return;
    }
    if (this.aborted) {
      listener();
      return;
    }
    this.listeners.push(listener);
  }

  removeEventListener(type: string, listener: () => void): void {
    if (type !== "abort") {
      return;
    }
    const idx = this.listeners.indexOf(listener);
    if (idx >= 0) {
      this.listeners.splice(idx, 1);
    }
  }

  throwIfAborted(): void {
    if (this.aborted) {
      throw this.reason ?? new Error("The operation was aborted.");
    }
  }

  _abort(reason?: unknown): void {
    if (this.aborted) {
      return;
    }
    this.aborted = true;
    this.reason = reason ?? new Error("The operation was aborted.");
    for (const listener of [...this.listeners]) {
      listener();
    }
    this.listeners.length = 0;
  }
}

export class GuestAbortController {
  readonly signal = new GuestAbortSignal();

  abort(reason?: unknown): void {
    this.signal._abort(reason);
  }
}

export interface PolyfillRequestInit {
  readonly method?: string;
  readonly headers?: GuestHeaders | readonly HeaderPair[] | Readonly<Record<string, string>>;
  readonly body?: Uint8Array | ArrayBuffer | string | null;
}

export class PolyfillRequest {
  readonly url: string;
  readonly method: string;
  readonly headers: GuestHeaders;
  private readonly bodyBytes: Uint8Array;

  constructor(url: string, init?: PolyfillRequestInit) {
    this.url = url;
    this.method = (init?.method ?? "GET").toUpperCase();
    this.headers = new GuestHeaders(init?.headers);
    const body = init?.body;
    if (body === null || body === undefined) {
      this.bodyBytes = new Uint8Array(0);
    } else if (typeof body === "string") {
      this.bodyBytes = textEncoder.encode(body);
    } else if (body instanceof Uint8Array) {
      this.bodyBytes = body;
    } else {
      this.bodyBytes = new Uint8Array(body);
    }
  }

  bytes(): Uint8Array {
    return this.bodyBytes;
  }

  arrayBuffer(): Promise<ArrayBuffer> {
    return Promise.resolve(this.bodyBytes.slice().buffer);
  }

  text(): Promise<string> {
    return Promise.resolve(textDecoder.decode(this.bodyBytes));
  }

  json<T = unknown>(): Promise<T> {
    return Promise.resolve(parseJson(textDecoder.decode(this.bodyBytes)) as T);
  }
}

export const MISSING_QUICKJS_APIS = [
  "setTimeout",
  "clearTimeout",
  "setInterval",
  "clearInterval",
  "setImmediate",
  "ReadableStream",
  "WritableStream",
  "TransformStream",
  "Blob",
  "File",
  "FormData",
  "Intl",
  "process",
  "WebSocket",
  "BroadcastChannel",
  "MessageChannel",
] as const;

export function installPolyfills(): void {
  const g = globalThis as Record<string, unknown>;
  if (typeof g.Request === "undefined") {
    g.Request = PolyfillRequest;
  }
  if (typeof g.AbortController === "undefined") {
    g.AbortController = GuestAbortController;
  }
  if (typeof g.AbortSignal === "undefined") {
    g.AbortSignal = GuestAbortSignal;
  }
}
