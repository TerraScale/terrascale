import { reportCallbackError } from '../report.js';
import type { SdkError } from '../result.js';
import type { AggregateRow, StoredDocument } from '../types.js';
import type { LiveSession } from './session.js';
import {
  applyFieldOps,
  isWireChange,
  isWireMove,
  isWireRow,
  nullRecord,
  type LiveResumeEntry,
  type LiveWatermark,
  type LiveWireRow,
} from './wire.js';

export type LiveStatus = 'connecting' | 'live' | 'reconnecting' | 'error' | 'closed';

export type LiveQueryKind = 'query' | 'doc' | 'aggregate' | 'search';

export interface LiveRow<T = Record<string, unknown>> extends StoredDocument<T> {
  readonly pending?: boolean;
}

export interface LiveSnapshot<T = Record<string, unknown>, K extends string = string> {
  readonly items: readonly LiveRow<T>[];
  readonly byId: ReadonlyMap<string, LiveRow<T>>;
  readonly total: number | null;
  readonly aggregateRows: readonly AggregateRow<K>[] | null;
  readonly status: LiveStatus;
  readonly error: SdkError | null;
  readonly at: LiveWatermark | null;
  readonly pending: boolean;
}

export type LiveListener = () => void;

export interface LiveReadable<S> {
  readonly subscribe: (listener: LiveListener) => () => void;
  readonly get: () => S;
}

export interface LiveQueryHandle<T = Record<string, unknown>, K extends string = string> extends LiveReadable<LiveSnapshot<T, K>> {
  readonly name: string;
  readonly collection: string;
  readonly kind: LiveQueryKind;
  readonly session: LiveSession;
  readonly closed: boolean;
  close(): void;
}

export interface OverlayMemo {
  readonly base: LiveRow<unknown> | undefined;
  readonly mutations: readonly object[];
  readonly result: LiveRow<unknown> | null;
}

export interface OverlayResult<T> {
  readonly items: readonly LiveRow<T>[];
  readonly pending: boolean;
}

export interface OverlaySource {
  fold<T, K extends string>(store: LiveStore<T, K>, server: readonly LiveRow<T>[]): OverlayResult<T>;
}

export interface DigestState {
  readonly total: number | null;
  readonly order: readonly string[];
  readonly hashes: ReadonlyMap<string, string>;
}

export type DeltaOutcome = 'applied' | 'resync';

const EMPTY_ITEMS: readonly LiveRow<never>[] = Object.freeze([]);

function sameItems<T>(left: readonly T[], right: readonly T[]): boolean {
  if (left === right) return true;
  const len = left.length;
  if (len !== right.length) return false;
  for (let index = 0; index < len; index++) {
    if (left[index] !== right[index]) return false;
  }
  return true;
}

function toRow<T>(row: LiveWireRow): LiveRow<T> {
  return { id: row.id, createdAt: row.createdAt, updatedAt: row.updatedAt, data: row.data as T };
}

function isPlain(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

export function sameRecord(left: unknown, right: unknown): boolean {
  if (left === right) return left !== 0 || Object.is(left, right);
  if (typeof left !== 'object' || typeof right !== 'object' || left === null || right === null) {
    return left !== left && right !== right;
  }
  if (Array.isArray(left)) {
    if (!Array.isArray(right) || left.length !== right.length) return false;
    for (let index = 0; index < left.length; index++) {
      const a = left[index];
      const b = right[index];
      if (a !== b && !sameRecord(a, b)) return false;
    }
    return true;
  }
  if (Array.isArray(right)) return false;
  const a = left as Readonly<Record<string, unknown>>;
  const b = right as Readonly<Record<string, unknown>>;
  let count = 0;
  for (const key in a) {
    if (!Object.hasOwn(a, key)) continue;
    if (!Object.hasOwn(b, key)) return false;
    const av = a[key];
    const bv = b[key];
    if (av === bv) {
      if (av === 0 && !Object.is(av, bv)) return false;
    } else if (typeof av === 'object' && av !== null && typeof bv === 'object' && bv !== null) {
      if (!sameRecord(av, bv)) return false;
    } else if (!(av !== av && bv !== bv)) {
      return false;
    }
    count++;
  }
  for (const key in b) {
    if (Object.hasOwn(b, key) && --count < 0) return false;
  }
  return count === 0;
}

function shareAggregates<K extends string>(
  previous: readonly AggregateRow<K>[] | null,
  next: readonly unknown[],
): readonly AggregateRow<K>[] {
  let rows: AggregateRow<K>[] | null = null;
  const prevLen = previous === null ? -1 : previous.length;
  let out = 0;
  const nextLen = next.length;
  for (let index = 0; index < nextLen; index++) {
    const value = next[index];
    if (!isPlain(value)) continue;
    const row = value as AggregateRow<K>;
    const before = previous !== null && out < prevLen ? previous[out] : undefined;
    const matched = before !== undefined && sameRecord(before, row);
    if (rows === null) {
      if (matched) {
        out++;
        continue;
      }
      rows = previous === null ? [] : previous.slice(0, out);
    }
    rows.push(matched ? before : row);
    out++;
  }
  if (rows === null) {
    if (previous !== null && out === prevLen) return previous;
    return previous === null ? [] : previous.slice(0, out);
  }
  return rows;
}

const MAX_INDEX_DEPTH = 64;

class LazyIndex<T> implements ReadonlyMap<string, LiveRow<T>> {
  readonly items: readonly LiveRow<T>[];
  readonly depth: number;
  #base: Map<string, LiveRow<T>> | undefined;
  #parent: LazyIndex<T> | undefined;
  #editId: string | undefined;
  #editRow: LiveRow<T> | null | undefined;
  #edits: Map<string, LiveRow<T> | null> | undefined;

  constructor(
    items: readonly LiveRow<T>[],
    parent?: LazyIndex<T>,
    depth = 0,
    editId?: string,
    editRow?: LiveRow<T> | null,
    edits?: Map<string, LiveRow<T> | null>,
  ) {
    this.items = items;
    this.#parent = parent;
    this.depth = depth;
    this.#editId = editId;
    this.#editRow = editRow;
    this.#edits = edits;
  }

  get size(): number { return this.items.length; }
  get [Symbol.toStringTag](): string { return 'Map'; }

  extend(
    items: readonly LiveRow<T>[],
    editId: string | undefined,
    editRow: LiveRow<T> | null | undefined,
    edits: Map<string, LiveRow<T> | null> | undefined,
  ): LazyIndex<T> {
    return this.depth >= MAX_INDEX_DEPTH ? new LazyIndex<T>(items) : new LazyIndex<T>(items, this, this.depth + 1, editId, editRow, edits);
  }

  has(key: string): boolean { return this.#lookup(key) !== undefined; }
  get(key: string): LiveRow<T> | undefined { return this.#lookup(key); }

  forEach(callbackfn: (value: LiveRow<T>, key: string, map: ReadonlyMap<string, LiveRow<T>>) => void, thisArg?: unknown): void {
    const items = this.items;
    for (let index = 0; index < items.length; index++) {
      const row = items[index] as LiveRow<T>;
      callbackfn.call(thisArg, row, row.id, this);
    }
  }

  entries() { return this.#materialize().entries(); }
  keys() { return this.#materialize().keys(); }
  values() { return this.#materialize().values(); }
  [Symbol.iterator]() { return this.#materialize()[Symbol.iterator](); }

  #lookup(key: string): LiveRow<T> | undefined {
    let node: LazyIndex<T> | undefined = this;
    while (node !== undefined) {
      if (node.#base !== undefined) return node.#base.get(key);
      if (node.#editId !== undefined) {
        if (node.#editId === key) return node.#editRow === null ? undefined : node.#editRow;
      } else if (node.#edits !== undefined) {
        const hit = node.#edits.get(key);
        if (hit !== undefined) return hit === null ? undefined : hit;
      }
      if (node.#parent === undefined) return node.#materialize().get(key);
      node = node.#parent;
    }
    return undefined;
  }

  #materialize(): Map<string, LiveRow<T>> {
    let map = this.#base;
    if (map === undefined) {
      map = new Map<string, LiveRow<T>>();
      const items = this.items;
      for (let index = 0; index < items.length; index++) {
        const row = items[index] as LiveRow<T>;
        map.set(row.id, row);
      }
      this.#base = map;
      this.#parent = undefined;
      this.#editId = undefined;
      this.#editRow = undefined;
      this.#edits = undefined;
    }
    return map;
  }
}

function createSnapshot<T, K extends string>(
  index: LazyIndex<T>,
  total: number | null,
  aggregateRows: readonly AggregateRow<K>[] | null,
  status: LiveStatus,
  error: SdkError | null,
  at: LiveWatermark | null,
): LiveSnapshot<T, K> {
  return { items: index.items, byId: index, total, aggregateRows, status, error, at, pending: false };
}

function notify(listener: LiveListener): void {
  try {
    listener();
  } catch (cause) {
    reportCallbackError(cause);
  }
}

export class LiveStore<T = Record<string, unknown>, K extends string = string> implements LiveQueryHandle<T, K> {
  readonly name: string;
  readonly collection: string;
  readonly kind: LiveQueryKind;
  readonly session: LiveSession;
  readonly memo = new Map<string, OverlayMemo>();
  readonly #onClose: (store: LiveStore<T, K>) => void;
  readonly #listeners = new Set<LiveListener>();
  #items: LiveRow<T>[] = [];
  #shared = false;
  #itemsMutated = false;
  #itemsReset = false;
  #freshRows: Set<string> | null = null;
  #rows = new Map<string, LiveRow<T>>();
  #positions: Map<string, number> | null = null;
  #hashes = new Map<string, string>();
  #digest: string | undefined;
  #total: number | null = null;
  #aggregates: readonly AggregateRow<K>[] | null = null;
  #aggRaw: string | null = null;
  #pendingAggRaw: string | null = null;
  #aggDirty = false;
  #status: LiveStatus = 'connecting';
  #error: SdkError | null = null;
  #at: LiveWatermark | null = null;
  #version = 0;
  #resetEpoch = 0;
  #serverItems: readonly LiveRow<T>[] = EMPTY_ITEMS;
  #serverDirty = false;
  #snapshotDirty = false;
  #notifiedItems: readonly LiveRow<T>[] = EMPTY_ITEMS;
  #notifiedTotal: number | null = null;
  #notifiedAgg: readonly AggregateRow<K>[] | null = null;
  #notifiedStatus: LiveStatus = 'connecting';
  #notifiedError: SdkError | null = null;
  #notifiedAt: LiveWatermark | null = null;
  #torn = false;
  #closed = false;
  #editReset = false;
  #editSingleId: string | undefined;
  #editSingleRow: LiveRow<T> | null | undefined;
  #editMulti: Map<string, LiveRow<T> | null> | undefined;
  #index: LazyIndex<T>;
  #snapshot: LiveSnapshot<T, K>;

  constructor(
    session: LiveSession,
    name: string,
    collection: string,
    kind: LiveQueryKind,
    _overlay: OverlaySource,
    onClose: (store: LiveStore<T, K>) => void,
  ) {
    this.session = session;
    this.name = name;
    this.collection = collection;
    this.kind = kind;
    this.#onClose = onClose;
    this.#index = new LazyIndex<T>(EMPTY_ITEMS);
    this.#snapshot = createSnapshot<T, K>(this.#index, null, null, 'connecting', null, null);
  }

  readonly subscribe = (listener: LiveListener): (() => void) => {
    this.#listeners.add(listener);
    return () => {
      this.#listeners.delete(listener);
    };
  };

  readonly get = (): LiveSnapshot<T, K> => {
    if (!this.#snapshotDirty && !this.#aggDirty) return this.#snapshot;
    this.#materializeAggregates();
    const previous = this.#snapshot;
    const items = this.#serverItems;
    const total = this.#torn ? previous.total : this.#total;
    if (
      items === previous.items &&
      total === previous.total &&
      this.#aggregates === previous.aggregateRows &&
      this.#status === previous.status &&
      this.#error === previous.error &&
      this.#at === previous.at
    ) {
      this.#snapshotDirty = false;
      return previous;
    }
    if (items !== this.#index.items) {
      this.#index = this.#editReset
        ? new LazyIndex<T>(items)
        : this.#index.extend(items, this.#editSingleId, this.#editSingleRow, this.#editMulti);
      this.#clearEdits(false);
    } else if (this.#editReset || this.#editSingleId !== undefined || this.#editMulti !== undefined) {
      this.#clearEdits(false);
    }
    this.#shared = true;
    this.#freshRows = null;
    this.#snapshotDirty = false;
    this.#snapshot = createSnapshot<T, K>(this.#index, total, this.#aggregates, this.#status, this.#error, this.#at);
    return this.#snapshot;
  };

  get closed(): boolean { return this.#closed; }
  get version(): number { return this.#version; }
  get resetEpoch(): number { return this.#resetEpoch; }
  get status(): LiveStatus { return this.#status; }
  get hasSnapshot(): boolean { return this.#digest !== undefined; }

  close(): void {
    if (!this.#closed) this.#onClose(this);
  }

  markClosed(error: SdkError | null): void {
    if (this.#closed) return;
    this.setStatus('closed', error);
    this.refresh();
    this.#closed = true;
    this.#listeners.clear();
    this.memo.clear();
  }

  setStatus(status: LiveStatus, error: SdkError | null): void {
    if (!this.#closed) {
      this.#status = status;
      this.#error = error;
    }
  }

  resumeEntry(): LiveResumeEntry | undefined {
    if (this.#digest === undefined) return undefined;
    const rows = nullRecord<string>();
    const items = this.#items;
    for (let index = 0; index < items.length; index++) {
      const id = (items[index] as LiveRow<T>).id;
      const hash = this.#hashes.get(id);
      if (hash !== undefined) rows[id] = hash;
    }
    return { d: this.#digest, rows };
  }

  digestState(): DigestState {
    this.#shared = true;
    this.#freshRows = null;
    const items = this.#items;
    const order = new Array<string>(items.length);
    for (let index = 0; index < items.length; index++) {
      order[index] = (items[index] as LiveRow<T>).id;
    }
    return { total: this.#total, order, hashes: new Map(this.#hashes) };
  }

  invalidate(): void { this.#digest = undefined; }

  serverRow(id: string): LiveRow<T> | undefined {
    this.#shared = true;
    this.#freshRows = null;
    return this.#rows.get(id);
  }

  applyRawAggregate(rawAgg: string, reset: boolean, at: LiveWatermark): DeltaOutcome {
    if (this.#closed) return 'applied';
    if (reset) {
      this.#resetState();
      this.#resetEpoch++;
    } else if (this.#torn) {
      return this.#resync();
    }
    this.#torn = false;
    this.#version++;
    if (rawAgg !== this.#aggRaw || this.#aggDirty) {
      this.#pendingAggRaw = rawAgg;
      this.#aggDirty = rawAgg !== this.#aggRaw;
    }
    if (this.#digest === undefined) this.#digest = '';
    this.#at = at;
    this.#serverDirty = true;
    return 'applied';
  }

  applyDelta(delta: unknown, at: LiveWatermark): DeltaOutcome {
    if (this.#closed) return 'applied';
    if (!isPlain(delta)) return this.#resync();
    const previousRows = this.#rows;
    const previousHashes = this.#hashes;
    const isReset = delta['reset'] === true;
    if (isReset) {
      this.#resetState();
    } else if (this.#torn) {
      return this.#resync();
    }
    this.#serverDirty = true;
    this.#version++;
    if (!this.#remove(delta['rm']) || !this.#change(delta['chg']) || !this.#put(delta['put'], previousRows, previousHashes)) {
      return this.#resync();
    }
    if (!this.#move(delta['mv'])) return this.#resync();
    this.#torn = false;
    if (isReset) this.#resetEpoch++;
    const total = delta['total'];
    if (total !== undefined) {
      this.#total = typeof total === 'number' && Number.isFinite(total) ? total : null;
    }
    const aggregates = delta['agg'];
    if (Array.isArray(aggregates)) {
      this.#aggRaw = null;
      this.#pendingAggRaw = null;
      this.#aggDirty = false;
      this.#aggregates = shareAggregates(this.#aggregates, aggregates);
    }
    const digest = delta['d'];
    if (typeof digest === 'string' && digest !== '') {
      this.#digest = digest;
    } else if (this.#digest === undefined) {
      this.#digest = '';
    }
    this.#at = at;
    return 'applied';
  }

  refresh(): void {
    if (this.#closed) return;
    if (!this.#torn && this.#serverDirty) {
      this.#serverDirty = false;
      const items = this.#items;
      if (this.#itemsMutated && items !== this.#serverItems && (!this.#itemsReset || !sameItems(items, this.#serverItems))) {
        this.#serverItems = items;
      }
      this.#itemsMutated = false;
      this.#itemsReset = false;
    }
    const items = this.#serverItems;
    const total = this.#torn ? this.#notifiedTotal : this.#total;
    if (
      !this.#aggDirty &&
      items === this.#notifiedItems &&
      total === this.#notifiedTotal &&
      this.#aggregates === this.#notifiedAgg &&
      this.#status === this.#notifiedStatus &&
      this.#error === this.#notifiedError &&
      this.#at === this.#notifiedAt
    ) {
      return;
    }
    this.#notifiedItems = items;
    this.#notifiedTotal = total;
    this.#notifiedAgg = this.#aggregates;
    this.#notifiedStatus = this.#status;
    this.#notifiedError = this.#error;
    this.#notifiedAt = this.#at;
    this.#snapshotDirty = true;
    const count = this.#listeners.size;
    if (count === 0) return;
    if (count === 1) {
      notify(this.#listeners.values().next().value as LiveListener);
      return;
    }
    for (const listener of Array.from(this.#listeners)) notify(listener);
  }

  #resetState(): void {
    this.#rows = new Map();
    this.#hashes = new Map();
    this.#positions = null;
    this.#items = [];
    this.#shared = false;
    this.#itemsMutated = true;
    this.#itemsReset = true;
    this.#freshRows = null;
    this.#total = null;
    this.#clearEdits(true);
  }

  #materializeAggregates(): void {
    if (!this.#aggDirty) return;
    this.#aggDirty = false;
    const raw = this.#pendingAggRaw;
    this.#pendingAggRaw = null;
    if (raw === null || raw === this.#aggRaw) return;
    let parsed: unknown;
    try {
      parsed = JSON.parse(raw);
    } catch {
      this.#resync();
      return;
    }
    if (!Array.isArray(parsed)) {
      this.#resync();
      return;
    }
    this.#aggRaw = raw;
    this.#aggregates = shareAggregates(this.#aggregates, parsed);
    this.#notifiedAgg = this.#aggregates;
  }

  #clearEdits(reset: boolean): void {
    this.#editReset = reset;
    this.#editSingleId = undefined;
    this.#editSingleRow = undefined;
    this.#editMulti = undefined;
  }

  #recordEdit(id: string, row: LiveRow<T> | null): void {
    if (this.#editReset) return;
    if (this.#editMulti !== undefined) {
      this.#editMulti.set(id, row);
      return;
    }
    if (this.#editSingleId === undefined || this.#editSingleId === id) {
      this.#editSingleId = id;
      this.#editSingleRow = row;
      return;
    }
    const multi = new Map<string, LiveRow<T> | null>();
    multi.set(this.#editSingleId, this.#editSingleRow as LiveRow<T> | null);
    multi.set(id, row);
    this.#editMulti = multi;
    this.#editSingleId = undefined;
    this.#editSingleRow = undefined;
  }

  #resync(): DeltaOutcome {
    this.#digest = undefined;
    this.#serverDirty = false;
    this.#itemsMutated = false;
    this.#itemsReset = false;
    this.#pendingAggRaw = null;
    this.#aggDirty = false;
    this.#torn = true;
    this.#clearEdits(true);
    return 'resync';
  }

  #writable(): LiveRow<T>[] {
    if (this.#shared) {
      this.#items = this.#items.slice();
      this.#shared = false;
    }
    this.#itemsMutated = true;
    return this.#items;
  }

  #position(id: string, row: LiveRow<T>): number {
    const items = this.#items;
    if (items.length <= 4096) {
      if (this.#positions !== null) this.#positions = null;
      return items.indexOf(row);
    }
    const positions = (this.#positions ??= this.#buildPositions(items));
    const hint = positions.get(id);
    if (hint !== undefined && items[hint] === row) return hint;
    const found = items.indexOf(row);
    if (found >= 0) positions.set(id, found);
    return found;
  }

  #buildPositions(items: readonly LiveRow<T>[]): Map<string, number> {
    const map = new Map<string, number>();
    for (let index = 0; index < items.length; index++) {
      map.set((items[index] as LiveRow<T>).id, index);
    }
    return map;
  }

  #remove(value: unknown): boolean {
    if (value === undefined) return true;
    if (!Array.isArray(value)) return false;
    const count = value.length;
    if (count === 0) return true;
    if (count === 1) {
      const id: unknown = value[0];
      if (typeof id !== 'string') return false;
      const row = this.#rows.get(id);
      this.#hashes.delete(id);
      if (row === undefined) return true;
      const position = this.#position(id, row);
      if (position >= 0) {
        const items = this.#writable();
        items.splice(position, 1);
        const positions = this.#positions;
        if (positions !== null) {
          for (let index = position; index < items.length; index++) {
            positions.set((items[index] as LiveRow<T>).id, index);
          }
          positions.delete(id);
        }
      }
      this.#rows.delete(id);
      this.#freshRows?.delete(id);
      this.#recordEdit(id, null);
      return true;
    }
    let removed: Set<string> | undefined;
    for (let index = 0; index < count; index++) {
      const id: unknown = value[index];
      if (typeof id !== 'string') return false;
      this.#hashes.delete(id);
      if (this.#rows.delete(id)) {
        this.#positions?.delete(id);
        this.#freshRows?.delete(id);
        this.#recordEdit(id, null);
        (removed ??= new Set<string>()).add(id);
      }
    }
    if (removed === undefined) return true;
    const source = this.#items;
    const next: LiveRow<T>[] = [];
    const positions = this.#positions;
    for (let index = 0; index < source.length; index++) {
      const row = source[index] as LiveRow<T>;
      if (!removed.has(row.id)) {
        if (positions !== null) positions.set(row.id, next.length);
        next.push(row);
      }
    }
    this.#items = next;
    this.#shared = false;
    this.#itemsMutated = true;
    return true;
  }

  #change(value: unknown): boolean {
    if (value === undefined) return true;
    if (!Array.isArray(value)) return false;
    for (let index = 0; index < value.length; index++) {
      const change: unknown = value[index];
      if (!isWireChange(change)) return false;
      const id = change[0];
      const row = this.#rows.get(id);
      if (row === undefined) return false;
      const inPlace = !this.#shared && this.#freshRows !== null && this.#freshRows.has(id);
      const next = applyFieldOps(row, change[2], inPlace);
      if (next === null) return false;
      if (next !== row) {
        const position = this.#position(id, row);
        if (position < 0) return false;
        this.#writable()[position] = next;
        this.#rows.set(id, next);
        if (!this.#shared) (this.#freshRows ??= new Set<string>()).add(id);
        this.#recordEdit(id, next);
      }
      this.#hashes.set(id, change[1]);
    }
    return true;
  }

  #put(value: unknown, previousRows: ReadonlyMap<string, LiveRow<T>>, previousHashes: ReadonlyMap<string, string>): boolean {
    if (value === undefined) return true;
    if (!Array.isArray(value)) return false;
    for (let index = 0; index < value.length; index++) {
      const row: unknown = value[index];
      if (!isWireRow(row)) return false;
      const id = row.id;
      const existing = this.#rows.get(id);
      const known = existing ?? previousRows.get(id);
      const knownHash = this.#hashes.get(id) ?? previousHashes.get(id);
      const next = known !== undefined && knownHash === row.h ? known : toRow<T>(row);
      const position = existing === undefined ? -1 : this.#position(id, existing);
      if (position < 0) {
        const items = this.#writable();
        if (this.#positions !== null) this.#positions.set(id, items.length);
        items.push(next);
        this.#recordEdit(id, next);
      } else if (existing !== next) {
        this.#writable()[position] = next;
        this.#recordEdit(id, next);
      }
      if (existing !== next) {
        this.#rows.set(id, next);
        this.#freshRows?.delete(id);
      }
      this.#hashes.set(id, row.h);
    }
    return true;
  }

  #move(value: unknown): boolean {
    if (value === undefined) return true;
    if (!Array.isArray(value)) return false;
    for (let index = 0; index < value.length; index++) {
      const move: unknown = value[index];
      if (!isWireMove(move)) return false;
      const id = move[0];
      const afterId = move[1];
      const row = this.#rows.get(id);
      const from = row === undefined ? -1 : this.#position(id, row);
      if (row === undefined || from < 0) return false;
      let to: number;
      if (afterId === null) {
        to = 0;
      } else {
        if (afterId === id) return false;
        const anchorRow = this.#rows.get(afterId);
        const anchor = anchorRow === undefined ? -1 : this.#position(afterId, anchorRow);
        if (anchorRow === undefined || anchor < 0) return false;
        to = from < anchor ? anchor : anchor + 1;
      }
      if (from === to) continue;
      const items = this.#writable();
      const positions = this.#positions;
      if (from < to) {
        for (let slot = from; slot < to; slot++) {
          const shifted = items[slot + 1] as LiveRow<T>;
          items[slot] = shifted;
          if (positions !== null) positions.set(shifted.id, slot);
        }
      } else {
        for (let slot = from; slot > to; slot--) {
          const shifted = items[slot - 1] as LiveRow<T>;
          items[slot] = shifted;
          if (positions !== null) positions.set(shifted.id, slot);
        }
      }
      items[to] = row;
      if (positions !== null) positions.set(id, to);
    }
    return true;
  }
}
