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
  type LiveAggregateRow,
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

const EMPTY_INDEX: ReadonlyMap<string, LiveRow<never>> = new Map();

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

function shareAggregates<K extends string>(
  previous: readonly AggregateRow<K>[] | null,
  next: readonly LiveAggregateRow[],
): readonly AggregateRow<K>[] {
  const rows = next.map((row, index) => {
    const before = previous?.[index];
    return before !== undefined && JSON.stringify(before) === JSON.stringify(row) ? before : (row as AggregateRow<K>);
  });
  return previous !== null && sameItems(previous, rows) ? previous : rows;
}

function reportListenerError(cause: unknown): void {
  queueMicrotask(() => {
    throw cause;
  });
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
  #order: string[] = [];
  #rows = new Map<string, LiveRow<T>>();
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
    this.#snapshot = {
      items: EMPTY_ITEMS,
      byId: EMPTY_INDEX,
      total: null,
      aggregateRows: null,
      status: 'connecting',
      error: null,
      at: null,
      pending: false,
    };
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
    for (const id of this.#order) {
      const hash = this.#hashes.get(id);
      if (hash !== undefined) {
        rows[id] = hash;
      }
    }
    return { d: this.#digest, rows };
  }

  digestState(): DigestState {
    return { total: this.#total, order: [...this.#order], hashes: new Map(this.#hashes) };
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
      this.#order = [];
      this.#total = null;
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
      this.#aggregates = shareAggregates(this.#aggregates, aggregates.filter(isPlainRecord) as LiveAggregateRow[]);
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
      const next: LiveRow<T>[] = [];
      for (const id of this.#order) {
        const row = this.#rows.get(id);
        if (row !== undefined) {
          next.push(row);
        }
      }
      if (!sameItems(next, this.#serverItems)) {
        this.#serverItems = next;
      }
    }
    const folded = this.#overlay.fold(this, this.#serverItems);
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
    this.#snapshot = {
      items,
      byId: items === previous.items ? previous.byId : new Map(items.map((row) => [row.id, row])),
      total: this.#total,
      aggregateRows: this.#aggregates,
      status: this.#status,
      error: this.#error,
      at: this.#at,
      pending: folded.pending,
    };
    for (const listener of [...this.#listeners]) {
      try {
        listener();
      } catch (cause) {
        reportListenerError(cause);
      }
    }
  }

  #resync(): DeltaOutcome {
    this.#digest = undefined;
    return 'resync';
  }

  #remove(value: unknown): boolean {
    if (value === undefined) {
      return true;
    }
    if (!Array.isArray(value)) {
      return false;
    }
    const removed = new Set<string>();
    for (const id of value) {
      if (typeof id !== 'string') {
        return false;
      }
      this.#rows.delete(id);
      this.#hashes.delete(id);
      removed.add(id);
    }
    if (removed.size > 0) {
      this.#order = this.#order.filter((id) => !removed.has(id));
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
    for (const change of value) {
      if (!isWireChange(change)) {
        return false;
      }
      const [id, hash, ops] = change;
      const row = this.#rows.get(id);
      if (row === undefined) {
        return false;
      }
      const next = applyFieldOps(row, ops);
      if (next === null) {
        return false;
      }
      this.#rows.set(id, next);
      this.#hashes.set(id, hash);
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
    for (const row of value) {
      if (!isWireRow(row)) {
        return false;
      }
      const known = this.#rows.get(row.id) ?? previousRows.get(row.id);
      const knownHash = this.#hashes.get(row.id) ?? previousHashes.get(row.id);
      const next = known !== undefined && knownHash === row.h ? known : toRow<T>(row);
      if (!this.#rows.has(row.id)) {
        this.#order.push(row.id);
      }
      this.#rows.set(row.id, next);
      this.#hashes.set(row.id, row.h);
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
    const order = this.#order;
    for (const move of value) {
      if (!isWireMove(move)) {
        return false;
      }
      const [id, afterId] = move;
      const from = order.indexOf(id);
      if (from < 0) {
        return false;
      }
      order.splice(from, 1);
      if (afterId === null) {
        order.unshift(id);
        continue;
      }
      const anchor = order.indexOf(afterId);
      if (anchor < 0) {
        return false;
      }
      order.splice(anchor + 1, 0, id);
    }
    return true;
  }
}
