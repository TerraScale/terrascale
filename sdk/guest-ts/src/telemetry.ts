import { callHost, compactObject } from "./host.ts";
import { escapeHtml, raw, type SafeHtml } from "./html.ts";
import type { JsonObject } from "./types.ts";

export type TelemetryLevel = "error" | "warn";
export type MetricKind = "count" | "gauge" | "distribution";
export type TelemetryTagValue = string | number | boolean;
export type TelemetryTags = Readonly<Record<string, TelemetryTagValue>>;

export interface CaptureErrorOptions {
  readonly level?: TelemetryLevel;
  readonly fingerprint?: readonly string[];
  readonly tags?: TelemetryTags;
  readonly extra?: JsonObject;
  readonly type?: string;
  readonly message?: string;
}

export interface TelemetryScriptOptions {
  readonly src?: string;
  readonly nonce?: string;
}

export interface TelemetryClient {
  captureError(error: unknown, options?: CaptureErrorOptions): string | undefined;
  event(name: string, properties?: JsonObject): void;
  metric(name: string, kind: MetricKind, value: number, tags?: TelemetryTags): void;
  count(name: string, value?: number, tags?: TelemetryTags): void;
  gauge(name: string, value: number, tags?: TelemetryTags): void;
  distribution(name: string, value: number, tags?: TelemetryTags): void;
  setTags(tags: TelemetryTags): void;
  tag(key: string, value: TelemetryTagValue): void;
  scriptTag(options?: TelemetryScriptOptions): SafeHtml;
}

const MAX_TELEMETRY_PER_KIND = 50;
const MAX_CAUSE_DEPTH = 8;
const MAX_TYPE_LEN = 128;
const MAX_MESSAGE_LEN = 4096;
const MAX_STACK_LEN = 16384;
const MAX_TAG_COUNT = 20;
const MAX_TAG_KEY_LEN = 32;
const MAX_TAG_VAL_LEN = 64;
const MAX_METRIC_TAG_COUNT = 8;
const MAX_NAME_LEN = 64;
const MAX_FINGERPRINT_COUNT = 16;
const MAX_FINGERPRINT_LEN = 128;
const DEFAULT_SCRIPT_SRC = "/_ts/o.js";

let activeTags: Record<string, string> = {};
let activeTagCount = 0;
let errorCount = 0;
let eventCount = 0;
let metricCount = 0;

export function resetTelemetryScope(): void {
  activeTags = {};
  activeTagCount = 0;
  errorCount = 0;
  eventCount = 0;
  metricCount = 0;
}

function isTelemetryAvailable(): boolean {
  return typeof __hosts !== "undefined" && __hosts.includes("ts_telemetry");
}

function truncate(value: string, maxLen: number): string {
  if (value.length <= maxLen) {
    return value;
  }
  return value.slice(0, maxLen);
}

function safeString(value: unknown, maxLen: number): string {
  try {
    if (typeof value === "string") {
      return truncate(value, maxLen);
    }
    if (value === null) return "null";
    if (value === undefined) return "undefined";
    return truncate(String(value), maxLen);
  } catch {
    return "[unprintable]";
  }
}

function setTagInternal(target: Record<string, string>, key: string, value: TelemetryTagValue): void {
  const cleanKey = truncate(key.trim(), MAX_TAG_KEY_LEN);
  if (cleanKey.length === 0) {
    return;
  }
  target[cleanKey] = safeString(value, MAX_TAG_VAL_LEN);
}

export function setTelemetryTags(tags: TelemetryTags): void {
  try {
    const keys = Object.keys(tags);
    for (let i = 0; i < keys.length; i++) {
      const key = keys[i]!;
      const value = tags[key];
      if (value === undefined) continue;
      const cleanKey = truncate(key.trim(), MAX_TAG_KEY_LEN);
      if (cleanKey.length === 0) continue;
      const exists = Object.prototype.hasOwnProperty.call(activeTags, cleanKey);
      if (!exists && activeTagCount >= MAX_TAG_COUNT) {
        break;
      }
      activeTags[cleanKey] = safeString(value, MAX_TAG_VAL_LEN);
      if (!exists) {
        activeTagCount++;
      }
    }
  } catch {
  }
}

function mergeTags(overrides?: TelemetryTags, maxCount = MAX_TAG_COUNT): Record<string, string> | undefined {
  if (activeTagCount === 0 && !overrides) {
    return undefined;
  }
  const merged: Record<string, string> = {};
  let count = 0;
  if (activeTagCount > 0) {
    const keys = Object.keys(activeTags);
    for (let i = 0; i < keys.length && count < maxCount; i++) {
      const k = keys[i]!;
      merged[k] = activeTags[k]!;
      count++;
    }
  }
  if (overrides) {
    const keys = Object.keys(overrides);
    for (let i = 0; i < keys.length; i++) {
      const k = keys[i]!;
      const v = overrides[k];
      if (v === undefined) continue;
      const cleanKey = truncate(k.trim(), MAX_TAG_KEY_LEN);
      if (cleanKey.length === 0) continue;
      if (!Object.prototype.hasOwnProperty.call(merged, cleanKey) && count >= maxCount) {
        break;
      }
      if (!Object.prototype.hasOwnProperty.call(merged, cleanKey)) {
        count++;
      }
      setTagInternal(merged, cleanKey, v);
    }
  }
  return count > 0 ? merged : undefined;
}

interface ExtractedError {
  readonly type: string;
  readonly message: string;
  readonly stack: string | undefined;
  readonly causes: readonly { readonly type: string; readonly message: string }[];
}

function extractError(error: unknown, typeOverride?: string, messageOverride?: string): ExtractedError {
  let type = "Error";
  let message = "";
  let stack = "";
  const causes: { type: string; message: string }[] = [];

  if (error instanceof Error) {
    type = error.name || "Error";
    message = error.message || error.name || "Error";
    if (typeof error.stack === "string") {
      stack = error.stack;
    }
    const seen = new Set<unknown>();
    seen.add(error);
    let current: unknown = (error as { cause?: unknown }).cause;
    let depth = 0;
    while (current !== undefined && current !== null && depth < MAX_CAUSE_DEPTH && !seen.has(current)) {
      seen.add(current);
      if (current instanceof Error) {
        const cType = truncate(current.name || "Error", MAX_TYPE_LEN);
        const cMsg = truncate(current.message || cType, MAX_MESSAGE_LEN);
        causes.push({ type: cType, message: cMsg });
        const cStack = typeof current.stack === "string" && current.stack.length > 0 ? `\n${current.stack}` : "";
        stack += `\nCaused by: ${cType}: ${cMsg}${cStack}`;
        current = (current as { cause?: unknown }).cause;
      } else {
        const cMsg = safeString(current, MAX_MESSAGE_LEN);
        causes.push({ type: typeof current, message: cMsg });
        stack += `\nCaused by: ${cMsg}`;
        break;
      }
      depth++;
    }
  } else if (typeof error === "object" && error !== null) {
    const rec = error as Record<string, unknown>;
    type = typeof rec.name === "string" && rec.name.length > 0 ? rec.name : "Error";
    message =
      typeof rec.message === "string" && rec.message.length > 0
        ? rec.message
        : safeString(error, MAX_MESSAGE_LEN);
    if (typeof rec.stack === "string") {
      stack = rec.stack;
    }
  } else {
    type = typeof error === "string" ? "Error" : typeof error;
    message = safeString(error, MAX_MESSAGE_LEN);
  }

  return {
    type: truncate(typeOverride && typeOverride.length > 0 ? typeOverride : type, MAX_TYPE_LEN),
    message: truncate(messageOverride && messageOverride.length > 0 ? messageOverride : message, MAX_MESSAGE_LEN),
    stack: stack.length > 0 ? truncate(stack, MAX_STACK_LEN) : undefined,
    causes,
  };
}

export function captureError(error: unknown, options?: CaptureErrorOptions): string | undefined {
  try {
    if (errorCount >= MAX_TELEMETRY_PER_KIND || !isTelemetryAvailable()) {
      return undefined;
    }
    errorCount++;
    const extracted = extractError(error, options?.type, options?.message);
    const tags = mergeTags(options?.tags);
    let extra: JsonObject | undefined = options?.extra ? { ...options.extra } : undefined;
    if (extracted.causes.length > 0) {
      extra = extra ?? {};
      extra.causes = extracted.causes;
    }
    const level: TelemetryLevel = options?.level === "warn" ? "warn" : "error";
    const fingerprint =
      options?.fingerprint && options.fingerprint.length > 0
        ? options.fingerprint.slice(0, MAX_FINGERPRINT_COUNT).map((item) => truncate(item, MAX_FINGERPRINT_LEN))
        : undefined;
    const meta = compactObject({
      op: "captureError",
      type: extracted.type,
      message: extracted.message,
      stack: extracted.stack,
      level,
      fingerprint,
      tags,
      extra,
    });
    const result = callHost<{ readonly id?: unknown }>("ts_telemetry", meta);
    if (result.ok && result.data && typeof result.data.id === "string") {
      return result.data.id;
    }
    return undefined;
  } catch {
    return undefined;
  }
}

export function captureUnhandledError(error: unknown, extra?: JsonObject): void {
  captureError(error, {
    level: "error",
    extra: extra ? { unhandled: true, ...extra } : { unhandled: true },
  });
}

export function trackEvent(name: string, properties?: JsonObject): void {
  try {
    if (eventCount >= MAX_TELEMETRY_PER_KIND || !isTelemetryAvailable()) {
      return;
    }
    const cleanName = truncate(name.trim(), MAX_NAME_LEN);
    if (cleanName.length === 0) {
      return;
    }
    eventCount++;
    const meta = compactObject({
      op: "event",
      name: cleanName,
      properties: properties && Object.keys(properties).length > 0 ? properties : undefined,
    });
    callHost<JsonObject>("ts_telemetry", meta);
  } catch {
  }
}

export function recordMetric(
  name: string,
  kind: MetricKind,
  value: number,
  tags?: TelemetryTags,
): void {
  try {
    if (metricCount >= MAX_TELEMETRY_PER_KIND || !isTelemetryAvailable()) {
      return;
    }
    const cleanName = truncate(name.trim().toLowerCase(), MAX_NAME_LEN);
    if (cleanName.length === 0 || typeof value !== "number" || !Number.isFinite(value)) {
      return;
    }
    if (kind === "count" && value < 0) {
      return;
    }
    metricCount++;
    const meta = compactObject({
      op: "metric",
      name: cleanName,
      kind,
      value,
      tags: mergeTags(tags, MAX_METRIC_TAG_COUNT),
    });
    callHost<JsonObject>("ts_telemetry", meta);
  } catch {
  }
}

function safeScriptSrc(src: string | undefined): string {
  if (!src) {
    return DEFAULT_SCRIPT_SRC;
  }
  const trimmed = src.trim();
  if (trimmed.startsWith("/") && !trimmed.startsWith("//")) {
    return trimmed;
  }
  if (trimmed.startsWith("https://")) {
    return trimmed;
  }
  return DEFAULT_SCRIPT_SRC;
}

export interface AutoUpdateOptions {
  readonly idle?: number;
  readonly every?: number;
  readonly nonce?: string;
}

export function autoUpdateScript(request: { readonly mount: string }, options: AutoUpdateOptions = {}): SafeHtml {
  const src = escapeHtml(request.mount.replace(/\/+$/, "") + "/_ts/u.js");
  let tag = `<script defer src="${src}"`;
  if (options.idle) tag += ` data-idle="${escapeHtml(String(options.idle))}"`;
  if (options.every) tag += ` data-every="${escapeHtml(String(options.every))}"`;
  if (options.nonce) tag += ` nonce="${escapeHtml(options.nonce)}"`;
  return raw(tag + "></script>");
}

export function telemetryScript(options?: TelemetryScriptOptions): SafeHtml {
  const src = escapeHtml(safeScriptSrc(options?.src));
  const nonce = options?.nonce && options.nonce.trim().length > 0
    ? ` nonce="${escapeHtml(options.nonce.trim())}"`
    : "";
  return raw(`<script defer src="${src}"${nonce}></script>`);
}

export function createTelemetryClient(): TelemetryClient {
  return {
    captureError,
    event: trackEvent,
    metric: recordMetric,
    count: (name, value = 1, tags) => recordMetric(name, "count", value, tags),
    gauge: (name, value, tags) => recordMetric(name, "gauge", value, tags),
    distribution: (name, value, tags) => recordMetric(name, "distribution", value, tags),
    setTags: setTelemetryTags,
    tag: (key, value) => setTelemetryTags({ [key]: value }),
    scriptTag: telemetryScript,
  };
}

export function startSpan(name: string): () => void;
export function startSpan<T>(name: string, block: () => T): T;
export function startSpan<T>(name: string, block?: () => T): T | (() => void) {
  const start = Date.now();
  const end = (failed = false) => {
    const us = Math.max(0, Date.now() - start) * 1000;
    try {
      callHost<JsonObject>("ts_telemetry", {
        op: "span",
        name,
        startAgoUs: us,
        durationUs: us,
        ...(failed ? { attributes: { error: "true" } } : {}),
      });
    } catch {}
  };
  if (!block) return () => end();
  let result: T;
  try {
    result = block();
  } catch (error) {
    end(true);
    throw error;
  }
  if (result instanceof Promise) {
    return result.then(
      (value: unknown) => {
        end();
        return value;
      },
      (error: unknown) => {
        end(true);
        throw error;
      },
    ) as T;
  }
  end();
  return result;
}
