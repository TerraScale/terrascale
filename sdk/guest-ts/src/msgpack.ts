import { err, ok, type Result } from "./result.ts";
import { MAX_META_DEPTH } from "./types.ts";

const textEncoder = new TextEncoder();
const textDecoder = new TextDecoder("utf-8", { fatal: true });

class ByteWriter {
  private buf: Uint8Array;
  private view: DataView;
  private len = 0;

  constructor(initial = 256) {
    this.buf = new Uint8Array(initial);
    this.view = new DataView(this.buf.buffer);
  }

  private ensure(extra: number): void {
    const needed = this.len + extra;
    if (needed <= this.buf.length) {
      return;
    }
    let nextCap = this.buf.length * 2;
    while (nextCap < needed) {
      nextCap *= 2;
    }
    const next = new Uint8Array(nextCap);
    next.set(this.buf.subarray(0, this.len), 0);
    this.buf = next;
    this.view = new DataView(this.buf.buffer);
  }

  u8(v: number): void {
    this.ensure(1);
    this.buf[this.len++] = v & 0xff;
  }

  u16(v: number): void {
    this.ensure(2);
    this.view.setUint16(this.len, v, false);
    this.len += 2;
  }

  u32(v: number): void {
    this.ensure(4);
    this.view.setUint32(this.len, v, false);
    this.len += 4;
  }

  i8(v: number): void {
    this.ensure(1);
    this.view.setInt8(this.len, v);
    this.len += 1;
  }

  i16(v: number): void {
    this.ensure(2);
    this.view.setInt16(this.len, v, false);
    this.len += 2;
  }

  i32(v: number): void {
    this.ensure(4);
    this.view.setInt32(this.len, v, false);
    this.len += 4;
  }

  f64(v: number): void {
    this.ensure(8);
    this.view.setFloat64(this.len, v, false);
    this.len += 8;
  }

  i64(v: bigint): void {
    this.ensure(8);
    this.view.setBigInt64(this.len, v, false);
    this.len += 8;
  }

  u64(v: bigint): void {
    this.ensure(8);
    this.view.setBigUint64(this.len, v, false);
    this.len += 8;
  }

  bytes(src: Uint8Array): void {
    this.ensure(src.length);
    this.buf.set(src, this.len);
    this.len += src.length;
  }

  finish(): Uint8Array {
    return this.buf.slice(0, this.len);
  }
}

function writeString(w: ByteWriter, value: string): void {
  const bytes = textEncoder.encode(value);
  const len = bytes.length;
  if (len <= 31) {
    w.u8(0xa0 | len);
  } else if (len <= 0xff) {
    w.u8(0xd9);
    w.u8(len);
  } else if (len <= 0xffff) {
    w.u8(0xda);
    w.u16(len);
  } else {
    w.u8(0xdb);
    w.u32(len);
  }
  w.bytes(bytes);
}

function writeNumber(w: ByteWriter, value: number): string | null {
  if (!Number.isFinite(value)) {
    return "Non-finite numbers are not allowed in MessagePack meta.";
  }
  if (Number.isInteger(value) && !Object.is(value, -0)) {
    if (value >= 0) {
      if (value <= 0x7f) {
        w.u8(value);
        return null;
      }
      if (value <= 0xff) {
        w.u8(0xcc);
        w.u8(value);
        return null;
      }
      if (value <= 0xffff) {
        w.u8(0xcd);
        w.u16(value);
        return null;
      }
      if (value <= 0xffffffff) {
        w.u8(0xce);
        w.u32(value);
        return null;
      }
      if (Number.isSafeInteger(value)) {
        w.u8(0xcf);
        w.u64(BigInt(value));
        return null;
      }
    } else {
      if (value >= -32) {
        w.u8(value & 0xff);
        return null;
      }
      if (value >= -128) {
        w.u8(0xd0);
        w.i8(value);
        return null;
      }
      if (value >= -32768) {
        w.u8(0xd1);
        w.i16(value);
        return null;
      }
      if (value >= -2147483648) {
        w.u8(0xd2);
        w.i32(value);
        return null;
      }
      if (Number.isSafeInteger(value)) {
        w.u8(0xd3);
        w.i64(BigInt(value));
        return null;
      }
    }
  }
  w.u8(0xcb);
  w.f64(value);
  return null;
}

function writeValue(w: ByteWriter, value: unknown, depth: number): string | null {
  if (value === null || value === undefined) {
    w.u8(0xc0);
    return null;
  }
  const kind = typeof value;
  if (kind === "boolean") {
    w.u8(value ? 0xc3 : 0xc2);
    return null;
  }
  if (kind === "number") {
    return writeNumber(w, value as number);
  }
  if (kind === "bigint") {
    const big = value as bigint;
    if (big >= 0n && big <= 0xffffffffffffffffn) {
      w.u8(0xcf);
      w.u64(big);
      return null;
    }
    if (big >= -0x8000000000000000n && big <= 0x7fffffffffffffffn) {
      w.u8(0xd3);
      w.i64(big);
      return null;
    }
    return "BigInt value exceeds 64-bit MessagePack range.";
  }
  if (kind === "string") {
    writeString(w, value as string);
    return null;
  }
  if (kind !== "object") {
    return `Unsupported value type '${kind}' in MessagePack meta.`;
  }
  if (value instanceof Date) {
    if (Number.isNaN(value.getTime())) {
      return "Invalid Date cannot be encoded in MessagePack meta.";
    }
    writeString(w, value.toISOString());
    return null;
  }
  if (value instanceof Uint8Array || value instanceof ArrayBuffer || ArrayBuffer.isView(value)) {
    return "Binary values are not allowed in MessagePack meta.";
  }
  if (depth >= MAX_META_DEPTH) {
    return "MessagePack nesting exceeds maximum depth.";
  }
  if (Array.isArray(value)) {
    const len = value.length;
    if (len <= 15) {
      w.u8(0x90 | len);
    } else if (len <= 0xffff) {
      w.u8(0xdc);
      w.u16(len);
    } else {
      w.u8(0xdd);
      w.u32(len);
    }
    for (let i = 0; i < len; i++) {
      const error = writeValue(w, value[i], depth + 1);
      if (error !== null) {
        return error;
      }
    }
    return null;
  }
  const obj = value as Record<string, unknown>;
  const keys: string[] = [];
  for (const k of Object.keys(obj)) {
    const v = obj[k];
    if (v !== undefined && typeof v !== "function" && typeof v !== "symbol") {
      keys.push(k);
    }
  }
  const len = keys.length;
  if (len <= 15) {
    w.u8(0x80 | len);
  } else if (len <= 0xffff) {
    w.u8(0xde);
    w.u16(len);
  } else {
    w.u8(0xdf);
    w.u32(len);
  }
  for (let i = 0; i < len; i++) {
    const k = keys[i] as string;
    writeString(w, k);
    const error = writeValue(w, obj[k], depth + 1);
    if (error !== null) {
      return error;
    }
  }
  return null;
}

class ByteReader {
  private readonly view: DataView;
  pos = 0;

  constructor(private readonly src: Uint8Array) {
    this.view = new DataView(src.buffer, src.byteOffset, src.byteLength);
  }

  get remaining(): number {
    return this.src.length - this.pos;
  }

  take(n: number): boolean {
    return n >= 0 && this.pos + n <= this.src.length;
  }

  u8(): number {
    const v = this.src[this.pos] as number;
    this.pos += 1;
    return v;
  }

  i8(): number {
    const v = this.view.getInt8(this.pos);
    this.pos += 1;
    return v;
  }

  u16(): number {
    const v = this.view.getUint16(this.pos, false);
    this.pos += 2;
    return v;
  }

  i16(): number {
    const v = this.view.getInt16(this.pos, false);
    this.pos += 2;
    return v;
  }

  u32(): number {
    const v = this.view.getUint32(this.pos, false);
    this.pos += 4;
    return v;
  }

  i32(): number {
    const v = this.view.getInt32(this.pos, false);
    this.pos += 4;
    return v;
  }

  u64(): bigint {
    const v = this.view.getBigUint64(this.pos, false);
    this.pos += 8;
    return v;
  }

  i64(): bigint {
    const v = this.view.getBigInt64(this.pos, false);
    this.pos += 8;
    return v;
  }

  f32(): number {
    const v = this.view.getFloat32(this.pos, false);
    this.pos += 4;
    return v;
  }

  f64(): number {
    const v = this.view.getFloat64(this.pos, false);
    this.pos += 8;
    return v;
  }

  slice(n: number): Uint8Array {
    const sub = this.src.subarray(this.pos, this.pos + n);
    this.pos += n;
    return sub;
  }
}

function readString(r: ByteReader, len: number): Result<string, string> {
  if (!r.take(len)) {
    return err("Truncated MessagePack string.");
  }
  const bytes = r.slice(len);
  try {
    return ok(textDecoder.decode(bytes));
  } catch {
    return err("Invalid UTF-8 in MessagePack string.");
  }
}

function readKey(r: ByteReader): Result<string, string> {
  if (!r.take(1)) {
    return err("Unexpected end of MessagePack map key.");
  }
  const marker = r.u8();
  let len: number;
  if ((marker & 0xe0) === 0xa0) {
    len = marker & 0x1f;
  } else if (marker === 0xd9) {
    if (!r.take(1)) return err("Truncated map key str8 length.");
    len = r.u8();
  } else if (marker === 0xda) {
    if (!r.take(2)) return err("Truncated map key str16 length.");
    len = r.u16();
  } else if (marker === 0xdb) {
    if (!r.take(4)) return err("Truncated map key str32 length.");
    len = r.u32();
  } else {
    return err("MessagePack map key must be a string.");
  }
  return readString(r, len);
}

function readArray(r: ByteReader, count: number, depth: number): Result<unknown[], string> {
  if (depth >= MAX_META_DEPTH) {
    return err("MessagePack nesting exceeds maximum depth.");
  }
  if (count > r.remaining) {
    return err("MessagePack array length exceeds remaining input.");
  }
  const out: unknown[] = new Array(count);
  for (let i = 0; i < count; i++) {
    const item = readValue(r, depth + 1);
    if (!item.ok) return item;
    out[i] = item.data;
  }
  return ok(out);
}

function readMap(r: ByteReader, count: number, depth: number): Result<Record<string, unknown>, string> {
  if (depth >= MAX_META_DEPTH) {
    return err("MessagePack nesting exceeds maximum depth.");
  }
  if (count * 2 > r.remaining) {
    return err("MessagePack map length exceeds remaining input.");
  }
  const out: Record<string, unknown> = Object.create(null) as Record<string, unknown>;
  for (let i = 0; i < count; i++) {
    const k = readKey(r);
    if (!k.ok) return k;
    const v = readValue(r, depth + 1);
    if (!v.ok) return v;
    if (k.data !== "__proto__") {
      out[k.data] = v.data;
    }
  }
  return ok(out);
}

function readValue(r: ByteReader, depth: number): Result<unknown, string> {
  if (!r.take(1)) {
    return err("Unexpected end of MessagePack input.");
  }
  const marker = r.u8();
  if (marker <= 0x7f) return ok(marker);
  if (marker >= 0xe0) return ok(marker - 256);
  if ((marker & 0xe0) === 0xa0) return readString(r, marker & 0x1f);
  if ((marker & 0xf0) === 0x90) return readArray(r, marker & 0x0f, depth);
  if ((marker & 0xf0) === 0x80) return readMap(r, marker & 0x0f, depth);

  switch (marker) {
    case 0xc0:
      return ok(null);
    case 0xc1:
      return err("Invalid MessagePack format byte 0xc1.");
    case 0xc2:
      return ok(false);
    case 0xc3:
      return ok(true);
    case 0xc4:
    case 0xc5:
    case 0xc6:
      return err("Binary values are not allowed in meta.");
    case 0xc7:
    case 0xc8:
    case 0xc9:
    case 0xd4:
    case 0xd5:
    case 0xd6:
    case 0xd7:
    case 0xd8:
      return err("Extension values are not allowed in meta.");
    case 0xca: {
      if (!r.take(4)) return err("Truncated float32 value.");
      const v = r.f32();
      return Number.isFinite(v) ? ok(v) : err("Non-finite float32 values are not allowed.");
    }
    case 0xcb: {
      if (!r.take(8)) return err("Truncated float64 value.");
      const v = r.f64();
      return Number.isFinite(v) ? ok(v) : err("Non-finite float64 values are not allowed.");
    }
    case 0xcc:
      return r.take(1) ? ok(r.u8()) : err("Truncated uint8 value.");
    case 0xcd:
      return r.take(2) ? ok(r.u16()) : err("Truncated uint16 value.");
    case 0xce:
      return r.take(4) ? ok(r.u32()) : err("Truncated uint32 value.");
    case 0xcf: {
      if (!r.take(8)) return err("Truncated uint64 value.");
      const v = r.u64();
      return ok(v <= 9007199254740991n ? Number(v) : v);
    }
    case 0xd0:
      return r.take(1) ? ok(r.i8()) : err("Truncated int8 value.");
    case 0xd1:
      return r.take(2) ? ok(r.i16()) : err("Truncated int16 value.");
    case 0xd2:
      return r.take(4) ? ok(r.i32()) : err("Truncated int32 value.");
    case 0xd3: {
      if (!r.take(8)) return err("Truncated int64 value.");
      const v = r.i64();
      return ok(v >= -9007199254740991n && v <= 9007199254740991n ? Number(v) : v);
    }
    case 0xd9:
      return r.take(1) ? readString(r, r.u8()) : err("Truncated str8 length.");
    case 0xda:
      return r.take(2) ? readString(r, r.u16()) : err("Truncated str16 length.");
    case 0xdb:
      return r.take(4) ? readString(r, r.u32()) : err("Truncated str32 length.");
    case 0xdc:
      return r.take(2) ? readArray(r, r.u16(), depth) : err("Truncated array16 length.");
    case 0xdd:
      return r.take(4) ? readArray(r, r.u32(), depth) : err("Truncated array32 length.");
    case 0xde:
      return r.take(2) ? readMap(r, r.u16(), depth) : err("Truncated map16 length.");
    case 0xdf:
      return r.take(4) ? readMap(r, r.u32(), depth) : err("Truncated map32 length.");
    default:
      return err("Unsupported MessagePack format byte.");
  }
}

export function encodeMessagePack(value: unknown): Result<Uint8Array, string> {
  const writer = new ByteWriter();
  const error = writeValue(writer, value, 0);
  if (error !== null) {
    return err(error);
  }
  return ok(writer.finish());
}

export function decodeMessagePack(bytes: Uint8Array): Result<unknown, string> {
  if (bytes.length === 0) {
    return err("MessagePack input is empty.");
  }
  const reader = new ByteReader(bytes);
  const value = readValue(reader, 0);
  if (!value.ok) {
    return value;
  }
  if (reader.remaining !== 0) {
    return err("Trailing bytes after MessagePack value.");
  }
  return value;
}

export function decodeMessagePackObject(bytes: Uint8Array): Result<Record<string, unknown>, string> {
  if (bytes.length === 0) {
    return err("Frame meta is empty.");
  }
  const first = bytes[0] as number;
  if ((first & 0xf0) !== 0x80 && first !== 0xde && first !== 0xdf) {
    return err("Frame meta must be a map.");
  }
  const decoded = decodeMessagePack(bytes);
  if (!decoded.ok) {
    return decoded;
  }
  return ok(decoded.data as Record<string, unknown>);
}
