import type { SdkError } from '../result.js';
import type { AggregateRow, StoredDocument } from '../types.js';
import type { LiveSession } from './session.js';
import {
  applyFieldOps,
  isPlainRecord,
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
  if (left === right) {
    return true;
  }
  if (left.length !== right.length) {
    return false;
  }
  for (let index = 0; index < left.length; index++) {
    if (left[index] !== right[index]) {
      return false;
    }
  }
  return true;
}

function toRow<T>(row: LiveWireRow): LiveRow<T> {
  return { id: row.id, createdAt: row.createdAt, updatedAt: row.updatedAt, data: row.data as T };
}

function sameValue(left: unknown, right: unknown): boolean {
  if (left === right) {
    return left !== 0 || Object.is(left, right);
  }
  if (typeof left !== 'object' || typeof right !== 'object' || left === null || right === null) {
    return left !== left && right !== right;
  }
  return sameRecord(left, right);
}

export function sameRecord(left: unknown, right: unknown): boolean {
  if (Object.is(left, right)) {
    return true;
  }
  if (typeof left !== 'object' || typeof right !== 'object' || left === null || right === null) {
    return false;
  }
  if (Array.isArray(left)) {
    if (!Array.isArray(right) || left.length !== right.length) {
      return false;
    }
    for (let index = 0; index < left.length; index++) {
      if (!sameValue(left[index], right[index])) {
        return false;
      }
    }
    return true;
  }
  if (Array.isArray(right)) {
    return false;
  }
  const a = left as Readonly<Record<string, unknown>>;
  const b = right as Readonly<Record<string, unknown>>;
  let count = 0;
  for (const key in a) {
    if (!Object.hasOwn(a, key)) {
      continue;
    }
    if (!Object.hasOwn(b, key) || !sameValue(a[key], b[key])) {
      return false;
    }
    count++;
  }
  for (const key in b) {
    if (Object.hasOwn(b, key) && --count < 0) {
      return false;
    }
  }
  return count === 0;
}

function shareAggregates<K extends string>(
  previous: readonly AggregateRow<K>[] | null,
  next: readonly unknown[],
): readonly AggregateRow<K>[] {
  let count = 0;
  for (let index = 0; index < next.length; index++) {
    if (isPlainRecord(next[index])) {
      count++;
    }
  }
  const rows: AggregateRow<K>[] = new Array<AggregateRow<K>>(count);
  let reused = previous !== null && previous.length === count;
  let out = 0;
  for (let index = 0; index < next.length; index++) {
    const value = next[index];
    if (!isPlainRecord(value)) {
      continue;
    }
    const row = value as AggregateRow<K>;
    const before = previous === null ? undefined : previous[out];
    if (before !== undefined && sameRecord(before, row)) {
      rows[out] = before;
    } else {
      rows[out] = row;
      reused = false;
    }
    out++;
  }
  return reused && previous !== null ? previous : rows;
}

interface IndexSource<T> {
  rows: ReadonlyMap<string, LiveRow<T>>;
  version: number;
}

class SnapshotIndex<T> implements ReadonlyMap<string, LiveRow<T>> {
  readonly #items: readonly LiveRow<T>[];
  readonly #source: IndexSource<T> | null;
  readonly #version: number;
  #built: Map<string, LiveRow<T>> | undefined;

  constructor(items: readonly LiveRow<T>[], source: IndexSource<T> | null) {
    this.#items = items;
    this.#source = source;
    this.#version = source === null ? -1 : source.version;
  }

  get items(): readonly LiveRow<T>[] {
    return this.#items;
  }

  get size(): number {
    const live = this.#live();
    return live === null ? this.#map().size : live.size;
  }

  get(id: string): LiveRow<T> | undefined {
    const live = this.#live();
    return live === null ? this.#map().get(id) : live.get(id);
  }

  has(id: string): boolean {
    const live = this.#live();
    return live === null ? this.#map().has(id) : live.has(id);
  }

  forEach(callback: (value: LiveRow<T>, key: string, map: ReadonlyMap<string, LiveRow<T>>) => void, thisArg?: unknown): void {
    this.#map().forEach((value, key) => {
      callback.call(thisArg, value, key, this);
    });
  }

  entries(): MapIterator<[string, LiveRow<T>]> {
    return this.#map().entries();
  }

  keys(): MapIterator<string> {
    return this.#map().keys();
  }

  values(): MapIterator<LiveRow<T>> {
    return this.#map().values();
  }

  [Symbol.iterator](): MapIterator<[string, LiveRow<T>]> {
    return this.#map().entries();
  }

  get [Symbol.toStringTag](): string {
    return 'Map';
  }

  #live(): ReadonlyMap<string, LiveRow<T>> | null {
    const source = this.#source;
    return source !== null && source.version === this.#version ? source.rows : null;
  }

  #map(): Map<string, LiveRow<T>> {
    let map = this.#built;
    if (map === undefined) {
      map = new Map<string, LiveRow<T>>();
      const items = this.#items;
      for (let index = 0; index < items.length; index++) {
        const row = items[index] as LiveRow<T>;
        map.set(row.id, row);
      }
      this.#built = map;
    }
    return map;
  }
}

function createSnapshot<T, K extends string>(
  index: SnapshotIndex<T>,
  total: number | null,
  aggregateRows: readonly AggregateRow<K>[] | null,
  status: LiveStatus,
  error: SdkError | null,
  at: LiveWatermark | null,
  pending: boolean,
): LiveSnapshot<T, K> {
  return { items: index.items, byId: index, total, aggregateRows, status, error, at, pending };
}

function reportListenerError(cause: unknown): void {
  queueMicrotask(() => {
    throw cause;
  });
}

function notify(listener: LiveListener): void {
  try {
    listener();
  } catch (cause) {
    reportListenerError(cause);
  }
}

export class LiveStore<T = Record<string, unknown>, K extends string = string> implements LiveQueryHandle<T, K> {
  readonly name: string;
  readonly collection: string;
  readonly kind: LiveQueryKind;
  readonly session: LiveSession;
  readonly memo = new Map<string, OverlayMemo>();
  readonly #overlay: OverlaySource;
  readonly #onClose: (store: LiveStore<T, K>) => void;
  readonly #listeners = new Set<LiveListener>();
  readonly #source: IndexSource<T>;
  #items: LiveRow<T>[] = [];
  #shared = false;
  #consistent = true;
  #rows = new Map<string, LiveRow<T>>();
  #positions = new Map<string, number>();
  #hashes = new Map<string, string>();
  #digest: string | undefined;
  #total: number | null = null;
  #aggregates: readonly AggregateRow<K>[] | null = null;
  #status: LiveStatus = 'connecting';
  #error: SdkError | null = null;
  #at: LiveWatermark | null = null;
  #version = 0;
  #serverItems: readonly LiveRow<T>[] = EMPTY_ITEMS;
  #serverDirty = false;
  #closed = false;
  #index: SnapshotIndex<T>;
  #snapshot: LiveSnapshot<T, K>;

  constructor(
    session: LiveSession,
    name: string,
    collection: string,
    kind: LiveQueryKind,
    overlay: OverlaySource,
    onClose: (store: LiveStore<T, K>) => void,
  ) {
    this.session = session;
    this.name = name;
    this.collection = collection;
    this.kind = kind;
    this.#overlay = overlay;
    this.#onClose = onClose;
    this.#source = { rows: this.#rows, version: 0 };
    this.#index = new SnapshotIndex<T>(EMPTY_ITEMS, null);
    this.#snapshot = createSnapshot<T, K>(this.#index, null, null, 'connecting', null, null, false);
  }

  readonly subscribe = (listener: LiveListener): (() => void) => {
    this.#listeners.add(listener);
    return () => {
      this.#listeners.delete(listener);
    };
  };

  readonly get = (): LiveSnapshot<T, K> => this.#snapshot;

  get closed(): boolean {
    return this.#closed;
  }

  get version(): number {
    return this.#version;
  }

  get status(): LiveStatus {
    return this.#status;
  }

  get hasSnapshot(): boolean {
    return this.#digest !== undefined;
  }

  close(): void {
    if (this.#closed) {
      return;
    }
    this.#onClose(this);
  }

  markClosed(error: SdkError | null): void {
    if (this.#closed) {
      return;
    }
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
    if (this.#digest === undefined) {
      return undefined;
    }
    const rows = nullRecord<string>();
    const items = this.#items;
    for (let index = 0; index < items.length; index++) {
      const id = (items[index] as LiveRow<T>).id;
      const hash = this.#hashes.get(id);
      if (hash !== undefined) {
        rows[id] = hash;
      }
    }
    return { d: this.#digest, rows };
  }

  digestState(): DigestState {
    const items = this.#items;
    const order = new Array<string>(items.length);
    for (let index = 0; index < items.length; index++) {
      order[index] = (items[index] as LiveRow<T>).id;
    }
    return { total: this.#total, order, hashes: new Map(this.#hashes) };
  }

  invalidate(): void {
    this.#digest = undefined;
  }

  serverRow(id: string): LiveRow<T> | undefined {
    return this.#rows.get(id);
  }

  applyDelta(delta: unknown, at: LiveWatermark): DeltaOutcome {
    if (this.#closed) {
      return 'applied';
    }
    if (!isPlainRecord(delta)) {
      return this.#resync();
    }
    const previousRows = this.#rows;
    const previousHashes = this.#hashes;
    if (delta['reset'] === true) {
      this.#rows = new Map();
      this.#hashes = new Map();
      this.#positions = new Map();
      this.#items = [];
      this.#shared = false;
      this.#consistent = true;
      this.#total = null;
      this.#touchRows();
    }
    this.#serverDirty = true;
    this.#version++;
    if (!this.#remove(delta['rm']) || !this.#change(delta['chg']) || !this.#put(delta['put'], previousRows, previousHashes)) {
      return this.#resync();
    }
    if (!this.#move(delta['mv'])) {
      return this.#resync();
    }
    if (Object.hasOwn(delta, 'total')) {
      const total = delta['total'];
      this.#total = typeof total === 'number' && Number.isFinite(total) ? total : null;
    }
    const aggregates = delta['agg'];
    if (Array.isArray(aggregates)) {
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
    if (this.#closed) {
      return;
    }
    if (this.#serverDirty) {
      this.#serverDirty = false;
      const items = this.#items;
      if (items !== this.#serverItems && !sameItems(items, this.#serverItems)) {
        this.#serverItems = items;
      }
      this.#shared = true;
    }
    const server = this.#serverItems;
    const folded = this.#overlay.fold(this, server);
    const previous = this.#snapshot;
    const items = sameItems(folded.items, previous.items) ? previous.items : folded.items;
    const unchanged =
      items === previous.items &&
      this.#total === previous.total &&
      this.#aggregates === previous.aggregateRows &&
      this.#status === previous.status &&
      this.#error === previous.error &&
      this.#at === previous.at &&
      folded.pending === previous.pending;
    if (unchanged) {
      return;
    }
    if (items !== this.#index.items) {
      const live = items === server && server === this.#items && this.#consistent;
      this.#index = new SnapshotIndex<T>(items, live ? this.#source : null);
    }
    this.#snapshot = createSnapshot<T, K>(
      this.#index,
      this.#total,
      this.#aggregates,
      this.#status,
      this.#error,
      this.#at,
      folded.pending,
    );
    if (this.#listeners.size === 0) {
      return;
    }
    if (this.#listeners.size === 1) {
      notify(this.#listeners.values().next().value as LiveListener);
      return;
    }
    for (const listener of Array.from(this.#listeners)) {
      notify(listener);
    }
  }

  #resync(): DeltaOutcome {
    this.#digest = undefined;
    this.#consistent = false;
    this.#touchRows();
    return 'resync';
  }

  #touchRows(): void {
    const source = this.#source;
    source.rows = this.#rows;
    source.version++;
  }

  #writable(): LiveRow<T>[] {
    if (this.#shared) {
      this.#items = this.#items.slice();
      this.#shared = false;
    }
    return this.#items;
  }

  #position(id: string, row: LiveRow<T>): number {
    const items = this.#items;
    const hint = this.#positions.get(id);
    if (hint !== undefined && items[hint] === row) {
      return hint;
    }
    const found = items.indexOf(row);
    if (found >= 0) {
      this.#positions.set(id, found);
    }
    return found;
  }

  #remove(value: unknown): boolean {
    if (value === undefined) {
      return true;
    }
    if (!Array.isArray(value)) {
      return false;
    }
    for (let index = 0; index < value.length; index++) {
      const id: unknown = value[index];
      if (typeof id !== 'string') {
        return false;
      }
      const row = this.#rows.get(id);
      this.#hashes.delete(id);
      if (row === undefined) {
        continue;
      }
      const position = this.#position(id, row);
      if (position >= 0) {
        this.#writable().splice(position, 1);
      }
      this.#rows.delete(id);
      this.#positions.delete(id);
      this.#touchRows();
    }
    return true;
  }

  #change(value: unknown): boolean {
    if (value === undefined) {
      return true;
    }
    if (!Array.isArray(value)) {
      return false;
    }
    for (let index = 0; index < value.length; index++) {
      const change: unknown = value[index];
      if (!isWireChange(change)) {
        return false;
      }
      const id = change[0];
      const row = this.#rows.get(id);
      if (row === undefined) {
        return false;
      }
      const next = applyFieldOps(row, change[2]);
      if (next === null) {
        return false;
      }
      if (next !== row) {
        const position = this.#position(id, row);
        if (position < 0) {
          return false;
        }
        this.#writable()[position] = next;
        this.#rows.set(id, next);
        this.#touchRows();
      }
      this.#hashes.set(id, change[1]);
    }
    return true;
  }

  #put(value: unknown, previousRows: ReadonlyMap<string, LiveRow<T>>, previousHashes: ReadonlyMap<string, string>): boolean {
    if (value === undefined) {
      return true;
    }
    if (!Array.isArray(value)) {
      return false;
    }
    for (let index = 0; index < value.length; index++) {
      const row: unknown = value[index];
      if (!isWireRow(row)) {
        return false;
      }
      const id = row.id;
      const existing = this.#rows.get(id);
      const known = existing ?? previousRows.get(id);
      const knownHash = this.#hashes.get(id) ?? previousHashes.get(id);
      const next = known !== undefined && knownHash === row.h ? known : toRow<T>(row);
      const position = existing === undefined ? -1 : this.#position(id, existing);
      if (position < 0) {
        const items = this.#writable();
        this.#positions.set(id, items.length);
        items.push(next);
      } else if (existing !== next) {
        this.#writable()[position] = next;
      }
      if (existing !== next) {
        this.#rows.set(id, next);
        this.#touchRows();
      }
      this.#hashes.set(id, row.h);
    }
    return true;
  }

  #move(value: unknown): boolean {
    if (value === undefined) {
      return true;
    }
    if (!Array.isArray(value)) {
      return false;
    }
    for (let index = 0; index < value.length; index++) {
      const move: unknown = value[index];
      if (!isWireMove(move)) {
        return false;
      }
      const id = move[0];
      const afterId = move[1];
      const row = this.#rows.get(id);
      const from = row === undefined ? -1 : this.#position(id, row);
      if (row === undefined || from < 0) {
        return false;
      }
      let anchorRow: LiveRow<T> | undefined;
      if (afterId !== null) {
        if (afterId === id) {
          return false;
        }
        anchorRow = this.#rows.get(afterId);
        if (anchorRow === undefined || this.#position(afterId, anchorRow) < 0) {
          return false;
        }
      }
      const items = this.#writable();
      items.splice(from, 1);
      this.#positions.delete(id);
      if (afterId === null) {
        items.unshift(row);
        this.#positions.set(id, 0);
        continue;
      }
      const anchor = this.#position(afterId, anchorRow as LiveRow<T>);
      if (anchor < 0) {
        return false;
      }
      items.splice(anchor + 1, 0, row);
      this.#positions.set(id, anchor + 1);
    }
    return true;
  }
}
