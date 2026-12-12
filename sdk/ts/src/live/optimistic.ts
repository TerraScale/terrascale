import { LIVE_STREAM_HEADER } from '../affinity.js';
import { parseBookmark, type CallSpec, type RequestOptions, type RequestPath, type Transport } from '../http.js';
import { isRecord as isPlainRecord } from '../http-errors.js';
import { reportCallbackError } from '../report.js';
import { createSdkError, fail, type SdkError, type SdkResult } from '../result.js';
import type { DeletedResponse, StoredDocument } from '../types.js';
import {
  collectionName,
  mergeData,
  mergeUnset,
  PendingMutation,
  sameList,
  ulid,
  writeWithBookmark,
  type AnyMutation,
  type LiveCollectionRef,
  type LiveInsertOptions,
  type LiveMutation,
  type LiveMutations,
  type LiveUpdateOptions,
  type WriteOutcome,
} from './mutation.js';
import type { LiveRow, LiveStore, OverlayMemo, OverlayResult, OverlaySource } from './store.js';
import { copyRecord, defineOwn, ownValue, vectorCovers, type LiveWatermark } from './wire.js';

const NOTHING_CHANGED: ReadonlySet<OverlayTarget> = new Set<OverlayTarget>();

export const DEFAULT_SETTLE_TIMEOUT_MS = 30_000;

export interface OverlayTarget {
  readonly collection: string;
  refresh(): void;
}

export interface QueryState {
  readonly store: OverlayTarget;
  readonly position: LiveWatermark | null;
  readonly healthy: boolean;
  readonly waiting: boolean;
}

export interface OptimisticHost {
  readonly transport: Transport;
  readonly settleTimeoutMs: number;
  path(...rest: readonly string[]): RequestPath;
  watches(collection: string): boolean;
  queries(): readonly QueryState[];
  streamId(): string | null;
  refresh(collections: ReadonlySet<string>): void;
}

export class OptimisticLayer implements OverlaySource, LiveMutations {
  readonly #host: OptimisticHost;
  readonly #mirrors = new Set<AnyMutation>();
  #pending: AnyMutation[] = [];
  #closed = false;

  constructor(host: OptimisticHost) {
    this.#host = host;
  }

  get size(): number {
    return this.#pending.length;
  }

  insert<T extends object = Record<string, unknown>>(
    collection: LiveCollectionRef,
    data: T,
    options?: LiveInsertOptions,
  ): LiveMutation<StoredDocument<T>> {
    const name = collectionName(collection);
    const id = options?.id ?? ulid();
    const now = new Date().toISOString();
    const body = isPlainRecord(data) ? copyRecord(data, 'id') : {};
    const row: LiveRow<unknown> = { id, createdAt: now, updatedAt: now, data: body, pending: true };
    const mutation = new PendingMutation<StoredDocument<T>>('insert', name, id, {
      row,
      into: options?.into ?? [],
      at: options?.at ?? 'start',
    });
    const payload = copyRecord(body);
    defineOwn(payload, 'id', id);
    return this.#start(mutation, { method: 'POST', path: this.#host.path('collections', name, 'documents'), json: payload, options });
  }

  update<T extends object = Record<string, unknown>>(
    collection: LiveCollectionRef,
    id: string,
    patch: Partial<T>,
    options?: LiveUpdateOptions,
  ): LiveMutation<StoredDocument<T>> {
    const name = collectionName(collection);
    const record = isPlainRecord(patch) ? patch : undefined;
    const changes = record === undefined ? {} : copyRecord(record, '$unset');
    const merged = mergeUnset(record === undefined ? undefined : ownValue(record, '$unset'), options?.unset);
    if (!Array.isArray(merged)) {
      const rejected = new PendingMutation<StoredDocument<T>>('update', name, id, { patch: changes });
      return this.#reject(rejected, merged as SdkError);
    }
    const unset: readonly string[] = merged;
    const mutation = new PendingMutation<StoredDocument<T>>('update', name, id, { patch: changes, unset });
    const payload = copyRecord(changes);
    if (unset.length > 0) {
      defineOwn(payload, '$unset', [...unset]);
    }
    return this.#start(mutation, {
      method: 'PATCH',
      path: this.#host.path('collections', name, 'documents', id),
      json: payload,
      options,
    });
  }

  delete(collection: LiveCollectionRef, id: string, options?: RequestOptions): LiveMutation<DeletedResponse> {
    const name = collectionName(collection);
    const mutation = new PendingMutation<DeletedResponse>('delete', name, id, {});
    return this.#start(mutation, { method: 'DELETE', idempotent: true, path: this.#host.path('collections', name, 'documents', id), options });
  }

  mirror(mutation: LiveMutation<unknown>): void {
    if (this.#closed || !(mutation instanceof PendingMutation) || (mutation.status !== 'pending' && mutation.status !== 'written')) {
      return;
    }
    const tracked = mutation as AnyMutation;
    if (this.#pending.includes(tracked)) {
      return;
    }
    this.#pending.push(tracked);
    this.#mirrors.add(tracked);
    this.#host.refresh(new Set([tracked.collection]));
    void tracked.settled.then(() => {
      if (tracked.status !== 'settled' && this.#mirrors.delete(tracked)) {
        this.#remove(tracked);
        this.#host.refresh(new Set([tracked.collection]));
      }
    });
  }

  fold<T, K extends string>(store: LiveStore<T, K>, server: readonly LiveRow<T>[]): OverlayResult<T> {
    if (this.#pending.length === 0) {
      if (store.memo.size > 0) {
        store.memo.clear();
      }
      return { items: server, pending: false };
    }
    const relevant = this.#pending.filter(
      (mutation) => mutation.collection === store.collection && (mutation.kind !== 'insert' || mutation.into.has(store)) && !mutation.cleared.has(store),
    );
    if (relevant.length === 0 || store.kind === 'aggregate') {
      store.memo.clear();
      return { items: server, pending: false };
    }
    const byId = new Map<string, AnyMutation[]>();
    for (const mutation of relevant) {
      const list = byId.get(mutation.id);
      if (list === undefined) {
        byId.set(mutation.id, [mutation]);
      } else {
        list.push(mutation);
      }
    }
    const items: LiveRow<T>[] = [];
    const used = new Set<string>();
    let touched = false;
    for (const row of server) {
      const mutations = byId.get(row.id);
      if (mutations === undefined) {
        items.push(row);
        continue;
      }
      used.add(row.id);
      const next = this.#patched(store, row, mutations);
      touched ||= next !== row;
      if (next !== null) {
        items.push(next);
      }
    }
    for (const [id, mutations] of byId) {
      const first = mutations[0];
      if (used.has(id) || first === undefined || first.kind !== 'insert') {
        continue;
      }
      used.add(id);
      const next = this.#patched(store, undefined, mutations);
      if (next === null) {
        continue;
      }
      touched = true;
      items.splice(this.#position(first, items), 0, next);
    }
    for (const id of [...store.memo.keys()]) {
      if (!used.has(id)) {
        store.memo.delete(id);
      }
    }
    return { items: touched ? items : server, pending: touched };
  }

  observe(queries: readonly QueryState[]): ReadonlySet<OverlayTarget> {
    if (this.#pending.length === 0) {
      return NOTHING_CHANGED;
    }
    const changed = new Set<OverlayTarget>();
    for (const mutation of [...this.#pending]) {
      if (mutation.result !== null && mutation.result.ok) {
        this.#sweep(mutation, mutation.result, queries, changed);
      }
    }
    return changed;
  }

  release(collection: string): void {
    if (this.#closed) {
      return;
    }
    if (this.#host.watches(collection)) {
      for (const store of this.observe(this.#host.queries())) {
        store.refresh();
      }
      return;
    }
    for (const mutation of Array.from(this.#pending)) {
      if (mutation.collection !== collection) {
        continue;
      }
      if (this.#mirrors.delete(mutation)) {
        this.#remove(mutation);
      } else if (mutation.result !== null && mutation.result.ok) {
        this.#remove(mutation);
        if (mutation.status === 'pending' || mutation.status === 'written') {
          mutation.finish('settled', mutation.result);
        }
      }
    }
  }

  close(error: SdkError): void {
    if (this.#closed) {
      return;
    }
    this.#closed = true;
    const pending = this.#pending;
    this.#pending = [];
    const failed = fail(error);
    for (const mutation of pending) {
      if (!this.#mirrors.has(mutation) && (mutation.status === 'pending' || mutation.status === 'written')) {
        if (mutation.result === null) {
          mutation.resolveWritten(failed);
          mutation.controller.abort();
        }
        mutation.finish('failed', failed);
      }
    }
    this.#mirrors.clear();
  }

  #reject<T>(mutation: PendingMutation<T>, error: SdkError): LiveMutation<T> {
    const result = fail(error);
    mutation.resolveWritten(result);
    mutation.finish('failed', result);
    return mutation;
  }

  #start<T>(mutation: PendingMutation<T>, spec: CallSpec): LiveMutation<T> {
    if (this.#closed) {
      return this.#reject(mutation, createSdkError('aborted', 'aborted', 'The live session is closed.'));
    }
    const tracked = mutation as unknown as AnyMutation;
    this.#pending.push(tracked);
    this.#host.refresh(new Set([mutation.collection]));
    mutation.timer = setTimeout(() => this.#expire(mutation), this.#host.settleTimeoutMs);
    const timer = mutation.timer as { unref?: () => void };
    timer.unref?.();
    const caller = spec.options?.signal;
    const onAbort = (): void => mutation.controller.abort(caller?.reason);
    if (caller?.aborted === true) {
      onAbort();
    } else {
      caller?.addEventListener('abort', onAbort, { once: true });
    }
    const streamId = this.#host.streamId();
    const headers = streamId === null ? spec.options?.headers : withStream(spec.options?.headers, streamId);
    const guarded: CallSpec = {
      ...spec,
      options: { ...spec.options, signal: mutation.controller.signal, ...(headers === undefined ? {} : { headers }) },
    };
    void writeWithBookmark<T>(this.#host.transport, guarded).then((outcome) => {
      caller?.removeEventListener('abort', onAbort);
      this.#written(mutation, outcome);
    });
    return mutation;
  }

  #expire<T>(mutation: PendingMutation<T>): void {
    mutation.timer = undefined;
    if (mutation.status !== 'pending' && mutation.status !== 'written') {
      return;
    }
    const result = mutation.result;
    if (result === null) {
      mutation.expired = true;
      mutation.controller.abort();
      return;
    }
    if (result.ok) {
      this.#remove(mutation as unknown as AnyMutation);
      mutation.finish('stale', result);
      this.#host.refresh(new Set([mutation.collection]));
    }
  }

  #written<T>(mutation: PendingMutation<T>, written: WriteOutcome<T>): void {
    const outcome = mutation.expired && !written.result.ok && written.result.error.kind === 'aborted' ? this.#unsettled(mutation, written) : written;
    mutation.result = outcome.result;
    mutation.bookmark = outcome.bookmark;
    mutation.parsed = parseBookmark(outcome.bookmark);
    mutation.resolveWritten(outcome.result);
    if (mutation.status === 'failed' || mutation.status === 'settled' || mutation.status === 'stale') {
      return;
    }
    const tracked = mutation as unknown as AnyMutation;
    if (!outcome.result.ok) {
      this.#remove(tracked);
      mutation.finish('failed', outcome.result);
      this.#host.refresh(new Set([mutation.collection]));
      return;
    }
    if (mutation.status === 'pending') {
      mutation.status = 'written';
    }
    if (!this.#host.watches(mutation.collection)) {
      this.#remove(tracked);
      mutation.finish('settled', outcome.result);
      this.#host.refresh(new Set([mutation.collection]));
      return;
    }
    if (mutation.parsed === null) {
      return;
    }
    const changed = new Set<OverlayTarget>();
    if (this.#sweep(tracked, outcome.result, this.#host.queries(), changed) || changed.size > 0) {
      this.#host.refresh(new Set([mutation.collection]));
    }
  }

  #sweep(mutation: AnyMutation, result: SdkResult<unknown>, queries: readonly QueryState[], changed: Set<OverlayTarget>): boolean {
    let open = false;
    let holding = false;
    for (const query of queries) {
      const store = query.store;
      const covered = query.position !== null && this.#covered(mutation, query.position);
      const shown = store.collection === mutation.collection && (mutation.kind !== 'insert' || mutation.into.has(store));
      if (shown && covered && !mutation.cleared.has(store)) {
        mutation.cleared.add(store);
        changed.add(store);
      }
      if (query.healthy ? !covered : query.waiting) {
        open = true;
      }
      if (shown && !mutation.cleared.has(store)) {
        holding = true;
      }
    }
    const mirrored = this.#mirrors.has(mutation);
    const settles = !open && !mirrored && (mutation.status === 'pending' || mutation.status === 'written');
    if (settles) {
      mutation.finish('settled', result);
    }
    if (!holding && (mirrored || mutation.status === 'settled')) {
      this.#remove(mutation);
      this.#mirrors.delete(mutation);
    }
    return settles;
  }

  #unsettled<T>(mutation: PendingMutation<T>, written: WriteOutcome<T>): WriteOutcome<T> {
    const deletion = mutation.kind === 'delete';
    const cause = written.result.ok ? undefined : written.result.error;
    const error = createSdkError(
      'timeout',
      'timeout',
      `The live ${mutation.kind} did not complete within ${this.#host.settleTimeoutMs}ms.`,
      null,
      cause,
      { retryable: deletion, outcomeUnknown: !deletion },
    );
    return { result: fail(error), bookmark: null };
  }

  #covered(mutation: AnyMutation, watermark: LiveWatermark): boolean {
    const parsed = mutation.parsed;
    return parsed === null || vectorCovers(watermark, parsed.originNode, parsed.seq);
  }

  #remove(mutation: AnyMutation): void {
    const index = this.#pending.indexOf(mutation);
    if (index >= 0) {
      this.#pending.splice(index, 1);
    }
  }

  #position<T>(mutation: AnyMutation, items: readonly LiveRow<T>[]): number {
    const at = mutation.at;
    if (at === 'start') {
      return 0;
    }
    if (at === 'end') {
      return items.length;
    }
    let index: number;
    try {
      index = at(items as readonly LiveRow<unknown>[]);
    } catch (cause) {
      mutation.at = 'start';
      reportCallbackError(cause);
      return 0;
    }
    return Number.isFinite(index) ? Math.min(Math.max(Math.trunc(index), 0), items.length) : items.length;
  }

  #patched<T, K extends string>(
    store: LiveStore<T, K>,
    base: LiveRow<T> | undefined,
    mutations: readonly AnyMutation[],
  ): LiveRow<T> | null {
    const memo = store.memo.get(mutations[0]?.id ?? '');
    if (memo !== undefined && memo.base === base && sameList(memo.mutations, mutations)) {
      return memo.result as LiveRow<T> | null;
    }
    let row: LiveRow<unknown> | null = base ?? null;
    for (const mutation of mutations) {
      switch (mutation.kind) {
        case 'insert':
          row ??= mutation.row;
          break;
        case 'update':
          row = row === null ? null : { ...row, data: mergeData(row.data, mutation.patch, mutation.unset), pending: true };
          break;
        case 'delete':
          row = null;
          break;
      }
    }
    const entry: OverlayMemo = { base, mutations, result: row };
    store.memo.set(mutations[0]?.id ?? '', entry);
    return row as LiveRow<T> | null;
  }
}

function withStream(headers: HeadersInit | undefined, streamId: string): HeadersInit | undefined {
  try {
    const merged = new Headers(headers);
    merged.set(LIVE_STREAM_HEADER, streamId);
    return merged;
  } catch {
    return headers;
  }
}
