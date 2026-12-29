import { parseJson, stringifyJson } from "./numbers.ts";
import { decodeMessagePackObject, encodeMessagePack } from "./msgpack.ts";
import { err, hostError, ok, type HostError, type Result } from "./result.ts";
import {
  FRAME_HEADER_SIZE,
  MAX_META_BYTES,
  WIRE_JSON,
  WIRE_MSGPACK,
  type JsonObject,
  type WireFormat,
} from "./types.ts";

const textEncoder = new TextEncoder();
const textDecoder = new TextDecoder("utf-8", { fatal: true });
const emptyBytes = new Uint8Array(0);

export interface DecodedFrame<M extends JsonObject = JsonObject> {
  readonly format: WireFormat;
  readonly meta: M;
  readonly body: Uint8Array;
}

export function readFrame<M extends JsonObject = JsonObject>(
  raw: Uint8Array,
  metadata: "json" | "http" = "json",
): Result<DecodedFrame<M>, HostError> {
  if (raw.length < FRAME_HEADER_SIZE) {
    return err(hostError("invalid_request", "Frame is shorter than 8 bytes."));
  }
  const formatByte = raw[0];
  let format: WireFormat;
  if (formatByte === WIRE_JSON) {
    format = WIRE_JSON;
  } else if (formatByte === WIRE_MSGPACK) {
    format = WIRE_MSGPACK;
  } else {
    return err(hostError("invalid_request", "Unsupported frame format."));
  }
  if (((raw[1] ?? 0) | (raw[2] ?? 0) | (raw[3] ?? 0)) !== 0) {
    return err(hostError("invalid_request", "Reserved frame header bytes must be zero."));
  }
  const view = new DataView(raw.buffer, raw.byteOffset, raw.byteLength);
  const metaLength = view.getUint32(4, true);
  if (metaLength === 0) {
    return err(hostError("invalid_request", "Frame meta must not be empty."));
  }
  if (metaLength > MAX_META_BYTES) {
    return err(hostError("limit_exceeded", "Frame meta exceeds the 1 MiB limit."));
  }
  if (metaLength > raw.length - FRAME_HEADER_SIZE) {
    return err(hostError("invalid_request", "Frame meta length exceeds frame length."));
  }
  const metaSlice = raw.subarray(FRAME_HEADER_SIZE, FRAME_HEADER_SIZE + metaLength);
  const body = raw.subarray(FRAME_HEADER_SIZE + metaLength);

  if (format === WIRE_JSON) {
    let text: string;
    try {
      text = textDecoder.decode(metaSlice);
    } catch {
      return err(hostError("invalid_request", "Frame meta is not valid UTF-8."));
    }
    let parsed: unknown;
    try {
      parsed = metadata === "http" ? JSON.parse(text) : parseJson(text);
    } catch {
      return err(hostError("invalid_request", "Frame meta is not valid JSON."));
    }
    if (typeof parsed !== "object" || parsed === null || Array.isArray(parsed)) {
      return err(hostError("invalid_request", "Frame meta must be a map."));
    }
    return ok({ format, meta: parsed as M, body });
  }

  const decoded = decodeMessagePackObject(metaSlice);
  if (!decoded.ok) {
    return err(hostError("invalid_request", decoded.error));
  }
  return ok({ format, meta: decoded.data as M, body });
}

export function writeFrame(
  format: WireFormat,
  meta: JsonObject,
  body: Uint8Array = emptyBytes,
): Result<Uint8Array, HostError> {
  let metaBytes: Uint8Array;
  if (format === WIRE_JSON) {
    try {
      metaBytes = textEncoder.encode(stringifyJson(meta));
    } catch {
      return err(hostError("invalid_request", "Frame meta could not be encoded as JSON."));
    }
  } else {
    const encoded = encodeMessagePack(meta);
    if (!encoded.ok) {
      return err(hostError("invalid_request", encoded.error));
    }
    metaBytes = encoded.data;
  }
  if (metaBytes.length === 0) {
    return err(hostError("invalid_request", "Frame meta must not be empty."));
  }
  if (metaBytes.length > MAX_META_BYTES) {
    return err(hostError("limit_exceeded", "Frame meta exceeds the 1 MiB limit."));
  }
  const out = new Uint8Array(FRAME_HEADER_SIZE + metaBytes.length + body.length);
  out[0] = format;
  const view = new DataView(out.buffer);
  view.setUint32(4, metaBytes.length, true);
  out.set(metaBytes, FRAME_HEADER_SIZE);
  if (body.length > 0) {
    out.set(body, FRAME_HEADER_SIZE + metaBytes.length);
  }
  return ok(out);
}
