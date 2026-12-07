import { BOOKMARK_HEADER, parseBookmark, type CallSpec, type ParsedBookmark, type RequestOptions, type RequestPath, type Transport } from '../http.js';
import { reportCallbackError } from '../report.js';
import { createSdkError, fail, ok, type SdkError, type SdkResult } from '../result.js';
import type { DeletedResponse, StoredDocument } from '../types.js';
import type { LiveQueryHandle, LiveRow, LiveStore, OverlayMemo, OverlayResult, OverlaySource } from './store.js';
import { isRecord as isPlainRecord } from '../http-errors.js';
import { copyRecord, defineOwn, ownValue, vectorCovers, type LiveWatermark } from './wire.js';

const NOTHING_SETTLED: ReadonlySet<string> = new Set<string>();

export const DEFAULT_SETTLE_TIMEOUT_MS = 30_000;

export type LiveMutationKind = 'insert' | 'update' | 'delete';

export type LiveMutationStatus = 'pending' | 'written' | 'stale' | 'settled' | 'failed';

export type InsertPosition = 'start' | 'end' | ((items: readonly LiveRow<unknown>[]) => number);

export type LiveCollectionRef = string | { readonly name: string };

export interface LiveMutation<T> {
  readonly id: string;
  readonly kind: LiveMutationKind;
  readonly collection: string;
  readonly status: LiveMutationStatus;
  readonly bookmark: string | null;
  readonly written: Promise<SdkResult<T>>;
  readonly settled: Promise<SdkResult<T>>;
}

export interface LiveInsertOptions extends RequestOptions {
  readonly id?: string;
  readonly into?: readonly LiveQueryHandle<unknown>[];
  readonly at?: InsertPosition;
}

export interface LiveUpdateOptions extends RequestOptions {
  readonly unset?: readonly string[];
}

export interface LiveMutations {
  insert<T extends object = Record<string, unknown>>(
    collection: LiveCollectionRef,
    data: T,
    options?: LiveInsertOptions,
  ): LiveMutation<StoredDocument<T>>;
  update<T extends object = Record<string, unknown>>(
    collection: LiveCollectionRef,
    id: string,
    patch: Partial<T>,
    options?: LiveUpdateOptions,
  ): LiveMutation<StoredDocument<T>>;
  delete(collection: LiveCollectionRef, id: string, options?: RequestOptions): LiveMutation<DeletedResponse>;
}

export interface OptimisticHost {
  readonly transport: Transport;
  readonly settleTimeoutMs: number;
  path(...rest: readonly string[]): RequestPath;
  watches(collection: string): boolean;
  watermark(): LiveWatermark | null;
  refresh(collections: ReadonlySet<string>): void;
}

export interface WriteOutcome<T> {
  readonly result: SdkResult<T>;
  readonly bookmark: string | null;
}

const CROCKFORD = '0123456789ABCDEFGHJKMNPQRSTVWXYZ';

let lastTime = -1;
const lastRandom = new Uint8Array(16);

export function ulid(now: number = Date.now()): string {
  const time = Math.max(0, Math.floor(now));
  if (time === lastTime) {
    let index = 15;
    while (index >= 0 && lastRandom[index] === 31) {
      lastRandom[index] = 0;
      index--;
    }
    if (index >= 0) {
      lastRandom[index] = (lastRandom[index] ?? 0) + 1;
    }
  } else {
    lastTime = time;
    const crypto = globalThis.crypto as Crypto | undefined;
    if (typeof crypto?.getRandomValues === 'function') {
      crypto.getRandomValues(lastRandom);
    } else {
      for (let index = 0; index < 16; index++) {
        lastRandom[index] = Math.floor(Math.random() * 32);
      }
    }
    for (let index = 0; index < 16; index++) {
      lastRandom[index] = (lastRandom[index] ?? 0) & 31;
    }
  }
  let prefix = '';
  let remaining = time;
  for (let index = 0; index < 10; index++) {
    prefix = CROCKFORD.charAt(remaining % 32) + prefix;
    remaining = Math.floor(remaining / 32);
  }
  let suffix = '';
  for (const digit of lastRandom) {
    suffix += CROCKFORD.charAt(digit);
  }
  return prefix + suffix;
}

export async function writeWithBookmark<T>(transport: Transport, spec: CallSpec): Promise<WriteOutcome<T>> {
  const response = await transport.jsonWithHeaders<T>(spec.method, spec.path, spec);
  if (!response.ok) {
    return { result: response, bookmark: null };
  }
  return { result: ok(response.data.data), bookmark: response.data.headers.get(BOOKMARK_HEADER) };
}

function collectionName(ref: LiveCollectionRef): string {
  return typeof ref === 'string' ? ref : ref.name;
}

function mergeData(data: unknown, patch: Readonly<Record<string, unknown>>, unset: readonly string[]): Record<string, unknown> {
  const next = isPlainRecord(data) ? copyRecord(data) : {};
  for (const key of Object.keys(patch)) {
    const value = patch[key];
    if (value !== undefined) {
      defineOwn(next, key, value);
    }
  }
  for (const key of unset) {
    if (Object.hasOwn(next, key)) {
      delete next[key];
    }
  }
  return next;
}

function invalidUnset(message: string): SdkError {
  return createSdkError('invalid', 'validation_error', message);
}

function collectUnset(source: unknown, label: string, seen: Set<string>, out: string[]): SdkError | null {
  if (source === undefined) {
    return null;
  }
  if (!Array.isArray(source)) {
    return invalidUnset(`${label} must be an array of field names.`);
  }
  for (let index = 0; index < source.length; index++) {
    const field: unknown = source[index];
    if (typeof field !== 'string' || field.trim().length === 0) {
      return invalidUnset(`${label} entries must be non-empty field names.`);
    }
    if (!seen.has(field)) {
      seen.add(field);
      out.push(field);
    }
  }
  return null;
}

function mergeUnset(fromPatch: unknown, fromOptions: unknown): readonly string[] | SdkError {
  const seen = new Set<string>();
  const out: string[] = [];
  return collectUnset(fromPatch, 'patch.$unset', seen, out) ?? collectUnset(fromOptions, 'options.unset', seen, out) ?? out;
}

function sameList(left: readonly object[], right: readonly object[]): boolean {
  return left.length === right.length && left.every((item, index) => item === right[index]);
}

class PendingMutation<T> implements LiveMutation<T> {
  readonly id: string;
  readonly kind: LiveMutationKind;
  readonly collection: string;
  readonly written: Promise<SdkResult<T>>;
  readonly settled: Promise<SdkResult<T>>;
  readonly patch: Readonly<Record<string, unknown>>;
  readonly unset: readonly string[];
  readonly row: LiveRow<unknown> | null;
  readonly into: ReadonlySet<object>;
  at: InsertPosition;
  status: LiveMutationStatus = 'pending';
  bookmark: string | null = null;
  parsed: ParsedBookmark | null = null;
  result: SdkResult<T> | null = null;
  timer: ReturnType<typeof setTimeout> | undefined;
  expired = false;
  readonly controller = new AbortController();
  #resolveWritten!: (result: SdkResult<T>) => void;
  #resolveSettled!: (result: SdkResult<T>) => void;

  constructor(
    kind: LiveMutationKind,
    collection: string,
    id: string,
    extra: {
      readonly patch?: Readonly<Record<string, unknown>>;
      readonly unset?: readonly string[];
      readonly row?: LiveRow<unknown>;
      readonly into?: readonly object[];
      readonly at?: InsertPosition;
    },
  ) {
    this.kind = kind;
    this.collection = collection;
    this.id = id;
    this.patch = extra.patch ?? {};
    this.unset = extra.unset ?? [];
    this.row = extra.row ?? null;
    this.into = new Set(extra.into ?? []);
    this.at = extra.at ?? 'start';
    this.written = new Promise((resolve) => {
      this.#resolveWritten = resolve;
    });
    this.settled = new Promise((resolve) => {
      this.#resolveSettled = resolve;
    });
  }

  resolveWritten(result: SdkResult<T>): void {
    this.#resolveWritten(result);
  }

  finish(status: 'settled' | 'stale' | 'failed', result: SdkResult<T>): void {
    if (this.timer !== undefined) {
      clearTimeout(this.timer);
      this.timer = undefined;
    }
    this.status = status;
    this.#resolveSettled(result);
  }
}

type AnyMutation = PendingMutation<unknown>;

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
      if (this.#mirrors.delete(tracked)) {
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
      (mutation) => mutation.collection === store.collection && (mutation.kind !== 'insert' || mutation.into.has(store)),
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

  observe(watermark: LiveWatermark): ReadonlySet<string> {
    if (this.#pending.length === 0) {
      return NOTHING_SETTLED;
    }
    const settled = new Set<string>();
    for (const mutation of [...this.#pending]) {
      if (mutation.result !== null && mutation.result.ok && this.#covered(mutation, watermark)) {
        this.#remove(mutation);
        if (!this.#mirrors.delete(mutation)) {
          mutation.finish('settled', mutation.result);
        }
        settled.add(mutation.collection);
      }
    }
    return settled;
  }

  release(collection: string): void {
    if (this.#closed || this.#host.watches(collection)) {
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
        mutation.finish('settled', mutation.result);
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
    for (const mutation of pending) {
      if (!this.#mirrors.has(mutation)) {
        mutation.finish('failed', fail(error));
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
    const guarded: CallSpec = { ...spec, options: { ...spec.options, signal: mutation.controller.signal } };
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
    const watermark = this.#host.watermark();
    const covered = mutation.parsed !== null && watermark !== null && this.#covered(tracked, watermark);
    if (covered || !this.#host.watches(mutation.collection)) {
      this.#remove(tracked);
      mutation.finish('settled', outcome.result);
      this.#host.refresh(new Set([mutation.collection]));
    }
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
