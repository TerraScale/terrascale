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

const EMPTY_DELTAS: Readonly<Record<string, LiveWireQueryDelta>> = Object.freeze({});

type Container = Record<string, unknown>;

const INVALID: unique symbol = Symbol('invalid');

export function ownValue(container: object, key: string): unknown {
  return Object.hasOwn(container, key) ? (container as Container)[key] : undefined;
}

export function defineOwn(target: object, key: string, value: unknown): void {
  Object.defineProperty(target, key, { value, enumerable: true, writable: true, configurable: true });
}

function setOwn(target: Container, key: string, value: unknown): void {
  if (key === '__proto__') {
    defineOwn(target, key, value);
  } else {
    target[key] = value;
  }
}

export function copyRecord(source: Readonly<Record<string, unknown>>, skip?: string): Container {
  if (!Object.hasOwn(source, '__proto__') && (skip === undefined || !Object.hasOwn(source, skip))) {
    return { ...source };
  }
  const copy: Container = {};
  for (const key of Object.keys(source)) {
    if (key !== skip) {
      setOwn(copy, key, (source as Container)[key]);
    }
  }
  return copy;
}

export function nullRecord<T>(): Record<string, T> {
  return Object.create(null) as Record<string, T>;
}

function isSegmentPath(path: unknown): path is readonly string[] {
  if (!Array.isArray(path) || path.length === 0) {
    return false;
  }
  for (let index = 0; index < path.length; index++) {
    if (typeof path[index] !== 'string') {
      return false;
    }
  }
  return true;
}

function applyAtCloned(
  container: unknown,
  path: readonly string[],
  index: number,
  op: LiveWireFieldOp,
  cloned: Set<object>,
): unknown {
  if (!isPlainRecord(container)) {
    return INVALID;
  }
  const key = path[index] as string;
  const present = Object.hasOwn(container, key);
  if (index === path.length - 1) {
    if (op[0] === '-') {
      if (!present) {
        return container;
      }
      if (cloned.has(container)) {
        delete (container as Container)[key];
        return container;
      }
      const copy = copyRecord(container, key);
      cloned.add(copy);
      return copy;
    }
    const value = op[2];
    if (present && Object.is((container as Container)[key], value)) {
      return container;
    }
    if (cloned.has(container)) {
      setOwn(container as Container, key, value);
      return container;
    }
    const copy = copyRecord(container);
    setOwn(copy, key, value);
    cloned.add(copy);
    return copy;
  }
  const child = present ? (container as Container)[key] : undefined;
  if (child === undefined) {
    if (op[0] === '-') {
      return container;
    }
    const fresh: Container = {};
    cloned.add(fresh);
    const created = applyAtCloned(fresh, path, index + 1, op, cloned);
    if (created === INVALID) {
      return INVALID;
    }
    if (cloned.has(container)) {
      setOwn(container as Container, key, created);
      return container;
    }
    const copy = copyRecord(container);
    setOwn(copy, key, created);
    cloned.add(copy);
    return copy;
  }
  const next = applyAtCloned(child, path, index + 1, op, cloned);
  if (next === INVALID) {
    return INVALID;
  }
  if (next === child) {
    return container;
  }
  if (cloned.has(container)) {
    setOwn(container as Container, key, next);
    return container;
  }
  const copy = copyRecord(container);
  setOwn(copy, key, next);
  cloned.add(copy);
  return copy;
}

export function applyFieldOps<TRow extends LiveRowData>(
  row: TRow,
  ops: readonly LiveWireFieldOp[],
  inPlace = false,
): TRow | null {
  const length = ops.length;
  if (length === 0) {
    return row;
  }
  let currentRow: Container = row as unknown as Container;
  let rowCloned = inPlace;
  let currentData: Container | null = null;
  let dataCloned = inPlace;
  let cloned: Set<object> | null = null;
  for (let index = 0; index < length; index++) {
    const op = ops[index];
    if (!Array.isArray(op) || (op[0] !== '=' && op[0] !== '-')) {
      return null;
    }
    if (op[0] === '=' && op.length < 3) {
      return null;
    }
    const path = op[1];
    if (!isSegmentPath(path)) {
      return null;
    }
    const rootKey = path[0] as string;
    if (rootKey !== 'data' && rootKey !== 'createdAt' && rootKey !== 'updatedAt') {
      return null;
    }
    const pathLength = path.length;
    if (pathLength === 2 && rootKey === 'data') {
      let data: unknown = currentData;
      if (data === null) {
        data = Object.hasOwn(currentRow, 'data') ? currentRow['data'] : undefined;
        if (!isPlainRecord(data)) {
          return null;
        }
        currentData = data;
      }
      const fieldKey = path[1] as string;
      const present = Object.hasOwn(data as Container, fieldKey);
      if (op[0] === '-') {
        if (present) {
          if (!dataCloned) {
            const copy = copyRecord(data as Container, fieldKey);
            currentData = copy;
            dataCloned = true;
            cloned?.add(copy);
            if (!rowCloned) {
              currentRow = copyRecord(currentRow);
              rowCloned = true;
              cloned?.add(currentRow);
            }
            currentRow['data'] = copy;
          } else {
            delete (data as Container)[fieldKey];
          }
        }
      } else {
        const value = op[2];
        if (!present || !Object.is((data as Container)[fieldKey], value)) {
          if (!dataCloned) {
            const copy = copyRecord(data as Container);
            setOwn(copy, fieldKey, value);
            currentData = copy;
            dataCloned = true;
            cloned?.add(copy);
            if (!rowCloned) {
              currentRow = copyRecord(currentRow);
              rowCloned = true;
              cloned?.add(currentRow);
            }
            currentRow['data'] = copy;
          } else {
            setOwn(data as Container, fieldKey, value);
          }
        }
      }
      continue;
    }
    if (pathLength === 1) {
      if (rootKey === 'data' && (op[0] === '-' || !isPlainRecord(op[2]))) {
        return null;
      }
      const present = Object.hasOwn(currentRow, rootKey);
      if (op[0] === '-') {
        if (present) {
          if (!rowCloned) {
            currentRow = copyRecord(currentRow, rootKey);
            rowCloned = true;
            cloned?.add(currentRow);
          } else {
            delete currentRow[rootKey];
          }
        }
      } else {
        const value = op[2];
        if (!present || !Object.is(currentRow[rootKey], value)) {
          if (!rowCloned) {
            currentRow = copyRecord(currentRow);
            rowCloned = true;
            cloned?.add(currentRow);
          }
          setOwn(currentRow, rootKey, value);
          if (rootKey === 'data') {
            currentData = value as Container;
            dataCloned = false;
          }
        }
      }
      continue;
    }
    if (cloned === null) {
      cloned = new Set<object>();
      if (rowCloned) {
        cloned.add(currentRow);
      }
      if (dataCloned && currentData !== null) {
        cloned.add(currentData);
      }
    }
    const next = applyAtCloned(currentRow, path, 0, op, cloned);
    if (next === INVALID) {
      return null;
    }
    if (next !== currentRow) {
      currentRow = next as Container;
      rowCloned = true;
    }
    const nextData = Object.hasOwn(currentRow, 'data') ? currentRow['data'] : undefined;
    if (isPlainRecord(nextData)) {
      currentData = nextData;
      dataCloned = cloned.has(nextData);
    } else {
      currentData = null;
      dataCloned = false;
    }
  }
  return currentRow as unknown as TRow;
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

export interface RawAggregateFrame {
  readonly w: LiveWatermark;
  readonly name: string;
  readonly reset: boolean;
  readonly rawAgg: string;
}

let cachedAggNode = '';
let cachedAggName = '';

function parseWatermarkFast(data: string, qIdx: number): LiveWatermark | null {
  if (!data.startsWith('{"w":{"e":', 0)) {
    return null;
  }
  let i = 10;
  let e = 0;
  while (i < qIdx) {
    const c = data.charCodeAt(i);
    if (c < 48 || c > 57) break;
    e = e * 10 + (c - 48);
    i++;
  }
  if (i === 10 || !data.startsWith(',"n":"', i)) {
    return null;
  }
  const nStart = i + 6;
  let n: string;
  let nEnd: number;
  const cn = cachedAggNode;
  if (cn.length > 0 && data.startsWith(cn, nStart) && data.startsWith('","s":', nStart + cn.length)) {
    n = cn;
    nEnd = nStart + cn.length;
  } else {
    nEnd = data.indexOf('","s":', nStart);
    if (nEnd <= nStart || nEnd >= qIdx) return null;
    n = data.slice(nStart, nEnd);
    if (n.indexOf('"') !== -1 || n.indexOf('\\') !== -1) return null;
    cachedAggNode = n;
  }
  i = nEnd + 6;
  const sStart = i;
  let s = 0;
  while (i < qIdx) {
    const c = data.charCodeAt(i);
    if (c < 48 || c > 57) break;
    s = s * 10 + (c - 48);
    i++;
  }
  if (i === sStart || !data.startsWith(',"vv":{"', i)) {
    return null;
  }
  const vnStart = i + 8;
  if (!data.startsWith(n, vnStart)) {
    return null;
  }
  const vnEnd = vnStart + n.length;
  if (data.charCodeAt(vnEnd) !== 34 || data.charCodeAt(vnEnd + 1) !== 58) {
    return null;
  }
  i = vnEnd + 2;
  const vsStart = i;
  let vs = 0;
  while (i < qIdx) {
    const c = data.charCodeAt(i);
    if (c < 48 || c > 57) break;
    vs = vs * 10 + (c - 48);
    i++;
  }
  if (i === vsStart || i + 3 !== qIdx || data.charCodeAt(i) !== 125 || data.charCodeAt(i + 1) !== 125 || data.charCodeAt(i + 2) !== 44) {
    return null;
  }
  return { e, n, s, vv: { [n]: vs } };
}

export function parseRawAggregateFrame(data: string): RawAggregateFrame | null {
  const len = data.length;
  if (
    len < 24 ||
    data.charCodeAt(0) !== 123 ||
    data.charCodeAt(len - 1) !== 125 ||
    data.charCodeAt(len - 2) !== 125 ||
    data.charCodeAt(len - 3) !== 125 ||
    data.charCodeAt(len - 4) !== 93
  ) {
    return null;
  }
  const qIdx = data.indexOf('"q":{"');
  if (qIdx <= 0 || qIdx > 512) {
    return null;
  }
  const nameStart = qIdx + 6;
  let name: string;
  let nameEnd: number;
  const cm = cachedAggName;
  if (cm.length > 0 && data.startsWith(cm, nameStart) && data.startsWith('":{', nameStart + cm.length)) {
    name = cm;
    nameEnd = nameStart + cm.length;
  } else {
    nameEnd = data.indexOf('":{', nameStart);
    if (nameEnd <= nameStart) return null;
    name = data.slice(nameStart, nameEnd);
    if (name.indexOf('"') !== -1 || name.indexOf('\\') !== -1) return null;
    cachedAggName = name;
  }
  const bodyStart = nameEnd + 3;
  let reset = false;
  let aggStart = -1;
  if (data.startsWith('"agg":[', bodyStart)) {
    aggStart = bodyStart + 6;
  } else if (data.startsWith('"reset":true,"agg":[', bodyStart)) {
    reset = true;
    aggStart = bodyStart + 19;
  } else if (data.startsWith('"reset":false,"agg":[', bodyStart)) {
    aggStart = bodyStart + 20;
  } else {
    return null;
  }
  if (data.indexOf(']}', aggStart) !== len - 4) {
    return null;
  }
  const w = parseWatermarkFast(data, qIdx);
  if (w !== null) {
    return { w, name, reset, rawAgg: data.slice(aggStart, len - 3) };
  }
  const prefix = parseObject(`${data.slice(0, qIdx)}"q":{}}`);
  if (prefix === null || !isWatermark(prefix['w']) || prefix['c'] !== undefined || prefix['sid'] !== undefined) {
    return null;
  }
  return { w: prefix['w'], name, reset, rawAgg: data.slice(aggStart, len - 3) };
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
  const frame: {
    w: LiveWatermark;
    c?: Readonly<Record<string, LiveWireCut>>;
    sid?: string;
    q: Readonly<Record<string, LiveWireQueryDelta>>;
  } = {
    w: body['w'],
    q: (q ?? EMPTY_DELTAS) as Readonly<Record<string, LiveWireQueryDelta>>,
  };
  if (isPlainRecord(c)) {
    frame.c = c as Readonly<Record<string, LiveWireCut>>;
  }
  if (typeof sid === 'string' && sid !== '') {
    frame.sid = sid;
  }
  return frame;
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
