import { readFrame, writeFrame } from "./frame.ts";
import { err, hostError, ok, type HostError, type HostErrorCode, type Result } from "./result.ts";
import { WIRE_JSON, type HostFunctionName, type JsonObject, type WireFormat } from "./types.ts";

export interface HostResponse<T> {
  readonly result: T;
  readonly body: Uint8Array;
}

const VALID_CODES = new Set<string>([
  "invalid_request",
  "not_found",
  "conflict",
  "precondition_failed",
  "forbidden",
  "limit_exceeded",
  "quota_exceeded",
  "unavailable",
  "wrong_region",
  "timeout",
  "blocked_address",
  "upstream_failed",
  "internal",
]);

let activeWire: WireFormat = WIRE_JSON;

export function getWireFormat(): WireFormat {
  return activeWire;
}

export function setWireFormat(format: WireFormat): void {
  activeWire = format;
}

function toHostErrorCode(value: unknown): HostErrorCode {
  if (typeof value === "string" && VALID_CODES.has(value)) {
    return value as HostErrorCode;
  }
  return "internal";
}

export function callHostRaw<T>(
  name: HostFunctionName,
  meta: JsonObject,
  body?: Uint8Array,
): Result<HostResponse<T>, HostError> {
  if (!__hosts.includes(name)) {
    return err(hostError("unavailable", "Host function " + name + " was not enabled at build time."));
  }
  const encoded = writeFrame(activeWire, meta, body);
  if (!encoded.ok) {
    return encoded;
  }
  const rawBytes = __host(name, encoded.data);
  const decoded = readFrame<JsonObject>(rawBytes);
  if (!decoded.ok) {
    return decoded;
  }
  const envelope = decoded.data.meta;
  if (envelope.ok === true) {
    return ok({
      result: envelope.result as T,
      body: decoded.data.body,
    });
  }
  const rawError = envelope.error;
  if (typeof rawError === "object" && rawError !== null) {
    const record = rawError as Record<string, unknown>;
    return err({
      code: toHostErrorCode(record.code),
      message: typeof record.message === "string" ? record.message : "The host call failed.",
      retryable: record.retryable === true,
    });
  }
  return err(hostError("internal", "Malformed host error response."));
}

export function callHost<T>(
  name: HostFunctionName,
  meta: JsonObject,
  body?: Uint8Array,
): Result<T, HostError> {
  const response = callHostRaw<T>(name, meta, body);
  if (!response.ok) {
    return response;
  }
  return ok(response.data.result);
}

export function readInputFrame<M extends JsonObject = JsonObject>(metadata: "json" | "http" = "json"): Result<
  { readonly format: WireFormat; readonly meta: M; readonly body: Uint8Array },
  HostError
> {
  const bytes = __input();
  const decoded = readFrame<M>(bytes, metadata);
  if (decoded.ok) {
    activeWire = decoded.data.format;
  }
  return decoded;
}

export function writeOutputFrame(
  meta: JsonObject,
  body?: Uint8Array,
  format: WireFormat = activeWire,
): Result<void, HostError> {
  const encoded = writeFrame(format, meta, body);
  if (!encoded.ok) {
    return encoded;
  }
  __output(encoded.data);
  return ok(undefined);
}

export function compactObject(input: Record<string, unknown>): JsonObject {
  const out: JsonObject = {};
  for (const key of Object.keys(input)) {
    const value = input[key];
    if (value !== undefined) {
      out[key] = value;
    }
  }
  return out;
}
