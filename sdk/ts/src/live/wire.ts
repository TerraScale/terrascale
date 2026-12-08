import { isRecord as isPlainRecord } from '../http-errors.js';
import type {
  AggregateRequest,
  FilterNode,
  IncludeSpec,
  JsonObject,
  JsonValue,
  SearchRequest,
  SortSpec,
  StoredDocument,
} from '../types.js';

export interface LiveWatermark {
  readonly e: number;
  readonly n: string;
  readonly s: number;
  readonly vv: Readonly<Record<string, number>>;
}

export type LiveWireSetOp = readonly ['=', readonly string[], JsonValue];

export type LiveWireUnsetOp = readonly ['-', readonly string[]];

export type LiveWireFieldOp = LiveWireSetOp | LiveWireUnsetOp;

export type LiveWireChange = readonly [id: string, hash: string, ops: readonly LiveWireFieldOp[]];

export type LiveWireMove = readonly [id: string, afterId: string | null];

export interface LiveWireRow {
  readonly id: string;
  readonly h: string;
  readonly createdAt: string;
  readonly updatedAt: string;
  readonly data: JsonObject;
}

export type LiveAggregateRow = Readonly<Record<string, JsonValue>>;

export interface LiveWireQueryDelta {
  readonly d?: string;
  readonly reset?: boolean;
  readonly total?: number | null;
  readonly rm?: readonly string[];
  readonly put?: readonly LiveWireRow[];
  readonly chg?: readonly LiveWireChange[];
  readonly mv?: readonly LiveWireMove[];
  readonly agg?: readonly LiveAggregateRow[];
}

export interface LiveWireCut {
  readonly s: number;
  readonly e?: number;
  readonly vv?: Readonly<Record<string, number>>;
}

export interface LiveWireFrame {
  readonly w: LiveWatermark;
  readonly c?: Readonly<Record<string, LiveWireCut>>;
  readonly sid?: string;
  readonly q: Readonly<Record<string, LiveWireQueryDelta>>;
}

export interface LiveWireError {
  readonly q?: string;
  readonly code: string;
  readonly message: string;
  readonly retryable: boolean;
}

export interface LiveWireReason {
  readonly reason: string;
}

export interface LiveQueryInput {
  readonly collection: string;
  readonly where?: FilterNode;
  readonly sort?: readonly SortSpec[];
  readonly include?: readonly IncludeSpec[];
  readonly select?: readonly string[];
  readonly limit?: number;
  readonly total?: boolean;
  readonly id?: string;
  readonly aggregate?: AggregateRequest;
  readonly search?: SearchRequest;
}

export interface LiveResumeEntry {
  readonly d: string;
  readonly rows: Readonly<Record<string, string>>;
}

export interface LiveRequest {
  readonly queries: Readonly<Record<string, LiveQueryInput>>;
  readonly resume?: Readonly<Record<string, LiveResumeEntry>>;
  readonly maxEventBytes?: number;
}

export type LiveRowData = StoredDocument<unknown>;

const ROOT_FIELDS: ReadonlySet<string> = new Set(['data', 'createdAt', 'updatedAt']);

type Container = Record<string, unknown>;

const INVALID: unique symbol = Symbol('invalid');

export function ownValue(container: object, key: string): unknown {
  return Object.hasOwn(container, key) ? (container as Container)[key] : undefined;
}

export function defineOwn(target: object, key: string, value: unknown): void {
  Object.defineProperty(target, key, { value, enumerable: true, writable: true, configurable: true });
}

export function copyRecord(source: Readonly<Record<string, unknown>>, skip?: string): Container {
  if (!Object.hasOwn(source, '__proto__') && (skip === undefined || !Object.hasOwn(source, skip))) {
    return { ...source };
  }
  const copy: Container = {};
  for (const key of Object.keys(source)) {
    if (key !== skip) {
      defineOwn(copy, key, (source as Container)[key]);
    }
  }
  return copy;
}

export function nullRecord<T>(): Record<string, T> {
  return Object.create(null) as Record<string, T>;
}

function withKey(container: Readonly<Record<string, unknown>>, key: string, value: unknown): Container {
  const copy = copyRecord(container);
  defineOwn(copy, key, value);
  return copy;
}

function isSegmentPath(path: unknown): path is readonly string[] {
  return Array.isArray(path) && path.length > 0 && path.every((segment) => typeof segment === 'string');
}

function applyAt(container: unknown, path: readonly string[], index: number, op: LiveWireFieldOp): unknown {
  if (!isPlainRecord(container)) {
    return INVALID;
  }
  const key = path[index] as string;
  const present = Object.hasOwn(container, key);
  if (index === path.length - 1) {
    if (op[0] === '-') {
      return present ? copyRecord(container, key) : container;
    }
    const value = op[2];
    return present && Object.is((container as Container)[key], value) ? container : withKey(container, key, value);
  }
  const child = present ? (container as Container)[key] : undefined;
  if (child === undefined) {
    if (op[0] === '-') {
      return container;
    }
    const created = applyAt({}, path, index + 1, op);
    return created === INVALID ? INVALID : withKey(container, key, created);
  }
  const next = applyAt(child, path, index + 1, op);
  if (next === INVALID) {
    return INVALID;
  }
  return next === child ? container : withKey(container, key, next);
}

export function applyFieldOps<TRow extends LiveRowData>(row: TRow, ops: readonly LiveWireFieldOp[]): TRow | null {
  let current: unknown = row;
  for (const op of ops) {
    if (!Array.isArray(op) || (op[0] !== '=' && op[0] !== '-') || !isSegmentPath(op[1])) {
      return null;
    }
    if (op[0] === '=' && op.length < 3) {
      return null;
    }
    if (!ROOT_FIELDS.has(op[1][0] as string)) {
      return null;
    }
    if (op[1].length === 1 && op[1][0] === 'data' && (op[0] === '-' || !isPlainRecord(op[2]))) {
      return null;
    }
    const next = applyAt(current, op[1], 0, op);
    if (next === INVALID) {
      return null;
    }
    current = next;
  }
  return current as TRow;
}

export function isWireRow(value: unknown): value is LiveWireRow {
  return (
    isPlainRecord(value) &&
    typeof value['id'] === 'string' &&
    value['id'] !== '' &&
    typeof value['h'] === 'string' &&
    typeof value['createdAt'] === 'string' &&
    typeof value['updatedAt'] === 'string' &&
    isPlainRecord(value['data'])
  );
}

export function isWireChange(value: unknown): value is LiveWireChange {
  return Array.isArray(value) && typeof value[0] === 'string' && typeof value[1] === 'string' && Array.isArray(value[2]);
}

export function isWireMove(value: unknown): value is LiveWireMove {
  return Array.isArray(value) && typeof value[0] === 'string' && (value[1] === null || typeof value[1] === 'string');
}

function isWatermark(value: unknown): value is LiveWatermark {
  return (
    isPlainRecord(value) &&
    typeof value['e'] === 'number' &&
    typeof value['n'] === 'string' &&
    typeof value['s'] === 'number' &&
    isPlainRecord(value['vv'])
  );
}

function parseObject(data: string): Readonly<Record<string, unknown>> | null {
  try {
    const parsed: unknown = JSON.parse(data);
    return isPlainRecord(parsed) ? parsed : null;
  } catch {
    return null;
  }
}

export function parseFrame(data: string): LiveWireFrame | null {
  const body = parseObject(data);
  if (body === null || !isWatermark(body['w'])) {
    return null;
  }
  const q = body['q'];
  if (q !== undefined && q !== null && !isPlainRecord(q)) {
    return null;
  }
  const c = body['c'];
  const sid = body['sid'];
  return {
    w: body['w'],
    ...(isPlainRecord(c) ? { c: c as Readonly<Record<string, LiveWireCut>> } : {}),
    ...(typeof sid === 'string' && sid !== '' ? { sid } : {}),
    q: (q ?? {}) as Readonly<Record<string, LiveWireQueryDelta>>,
  };
}

export function cutPosition(frame: LiveWireFrame, alias: string): LiveWatermark {
  const w = frame.w;
  const cuts = frame.c;
  const cut = cuts === undefined ? undefined : ownValue(cuts, alias);
  if (!isPlainRecord(cut) || typeof cut['s'] !== 'number' || !Number.isFinite(cut['s'])) {
    return w;
  }
  const seq = cut['s'];
  const epoch = cut['e'];
  const vv = nullRecord<number>();
  for (const node of Object.keys(w.vv)) {
    defineOwn(vv, node, (w.vv as Readonly<Record<string, number>>)[node]);
  }
  const changes = cut['vv'];
  if (isPlainRecord(changes)) {
    for (const node of Object.keys(changes)) {
      const value = changes[node];
      if (typeof value !== 'number' || !Number.isFinite(value)) {
        continue;
      }
      if (value === 0) {
        delete vv[node];
      } else {
        defineOwn(vv, node, value);
      }
    }
  }
  defineOwn(vv, w.n, seq);
  return { e: typeof epoch === 'number' && Number.isFinite(epoch) ? epoch : w.e, n: w.n, s: seq, vv };
}

export function parseWireError(data: string): LiveWireError {
  const body = parseObject(data) ?? {};
  const q = body['q'];
  const code = body['code'];
  const message = body['message'];
  return {
    ...(typeof q === 'string' && q !== '' ? { q } : {}),
    code: typeof code === 'string' && code !== '' ? code : 'live_error',
    message: typeof message === 'string' && message !== '' ? message : 'The live query failed.',
    retryable: body['retryable'] === true,
  };
}

export function parseWireReason(data: string, fallback: string): LiveWireReason {
  const reason = parseObject(data)?.['reason'];
  return { reason: typeof reason === 'string' && reason !== '' ? reason : fallback };
}

export function vectorCovers(watermark: LiveWatermark, originNode: string, seq: bigint): boolean {
  const reached = ownValue(watermark.vv, originNode);
  return typeof reached === 'number' && Number.isFinite(reached) && BigInt(Math.trunc(reached)) >= seq;
}

const encoder = new TextEncoder();

class DigestWriter {
  readonly #chunks: Uint8Array[] = [];
  #length = 0;

  tag(value: number): void {
    this.#push(Uint8Array.of(value));
  }

  int64(value: number): void {
    const buffer = new Uint8Array(8);
    new DataView(buffer.buffer).setBigInt64(0, BigInt(Math.trunc(value)), true);
    this.#push(buffer);
  }

  text(value: string): void {
    const bytes = encoder.encode(value);
    this.tag(1);
    this.int64(bytes.length);
    this.#push(bytes);
  }

  finish(): Uint8Array<ArrayBuffer> {
    const out = new Uint8Array(this.#length);
    let offset = 0;
    for (const chunk of this.#chunks) {
      out.set(chunk, offset);
      offset += chunk.length;
    }
    return out;
  }

  #push(bytes: Uint8Array): void {
    this.#chunks.push(bytes);
    this.#length += bytes.length;
  }
}

export function digestInput(total: number | null, order: readonly string[], hashes: ReadonlyMap<string, string>): Uint8Array {
  return digestBytes(total, order, hashes);
}

function digestBytes(total: number | null, order: readonly string[], hashes: ReadonlyMap<string, string>): Uint8Array<ArrayBuffer> {
  const writer = new DigestWriter();
  writer.tag(0x71);
  if (total === null) {
    writer.tag(0);
  } else {
    writer.tag(1);
    writer.int64(total);
  }
  writer.int64(order.length);
  for (const id of order) {
    writer.text(id);
    writer.text(hashes.get(id) ?? '');
  }
  return writer.finish();
}

function base64Url(bytes: Uint8Array): string {
  let binary = '';
  for (const byte of bytes) {
    binary += String.fromCharCode(byte);
  }
  return btoa(binary).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
}

export async function liveDigest(
  total: number | null,
  order: readonly string[],
  hashes: ReadonlyMap<string, string>,
): Promise<string | null> {
  const subtle = globalThis.crypto?.subtle;
  if (subtle === undefined) {
    return null;
  }
  const input = digestBytes(total, order, hashes);
  try {
    const hash = new Uint8Array(await subtle.digest('SHA-256', input));
    return base64Url(hash.subarray(0, 8));
  } catch {
    return null;
  }
}

export async function verifyDigest(
  total: number | null,
  order: readonly string[],
  hashes: ReadonlyMap<string, string>,
  expected: string,
): Promise<boolean | null> {
  const actual = await liveDigest(total, order, hashes);
  return actual === null ? null : actual === expected;
}
