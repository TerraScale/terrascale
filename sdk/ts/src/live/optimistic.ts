import { LIVE_STREAM_HEADER } from '../affinity.js';
import { parseBookmark, type CallSpec, type RequestOptions, type RequestPath, type Transport } from '../http.js';
import { isRecord as isPlainRecord } from '../http-errors.js';
import { createSdkError, fail, type SdkError, type SdkResult } from '../result.js';
import type { DeletedResponse, StoredDocument } from '../types.js';
import {
  collectionName,
  mergeUnset,
  PendingMutation,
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
import type { LiveRow, LiveStore, OverlayResult, OverlaySource } from './store.js';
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
  refresh?(collections: ReadonlySet<string>): void;
}

export class OptimisticLayer implements OverlaySource, LiveMutations {
  readonly #host: OptimisticHost;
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
    const mutation = new PendingMutation<StoredDocument<T>>('insert', name, id);
    const payload = isPlainRecord(data) ? copyRecord(data, 'id') : {};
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
    const merged = mergeUnset(record === undefined ? undefined : ownValue(record, '$unset'), options?.unset);
    if (!Array.isArray(merged)) {
      const rejected = new PendingMutation<StoredDocument<T>>('update', name, id);
      return this.#reject(rejected, merged as SdkError);
    }
    const unset: readonly string[] = merged;
    const mutation = new PendingMutation<StoredDocument<T>>('update', name, id);
    const payload = record === undefined ? {} : copyRecord(record, '$unset');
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
    const mutation = new PendingMutation<DeletedResponse>('delete', name, id);
    return this.#start(mutation, { method: 'DELETE', idempotent: true, path: this.#host.path('collections', name, 'documents', id), options });
  }

  mirror(_mutation: LiveMutation<unknown>): void {}

  fold<T, K extends string>(_store: LiveStore<T, K>, server: readonly LiveRow<T>[]): OverlayResult<T> {
    return { items: server, pending: false };
  }

  observe(queries: readonly QueryState[]): ReadonlySet<OverlayTarget> {
    for (let i = this.#pending.length - 1; i >= 0; i--) {
      const mutation = this.#pending[i];
      if (mutation?.result?.ok) {
        this.#settle(mutation, mutation.result, queries);
      }
    }
    return NOTHING_CHANGED;
  }

  release(_collection: string): void {
    if (!this.#closed && this.#pending.length > 0) {
      this.observe(this.#host.queries());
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
      if (mutation.status === 'pending' || mutation.status === 'written') {
        if (mutation.result === null) {
          mutation.resolveWritten(failed);
          mutation.controller.abort();
        }
        mutation.finish('failed', failed);
      }
    }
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
      return;
    }
    if (mutation.status === 'pending') {
      mutation.status = 'written';
    }
    this.#settle(tracked, outcome.result, this.#host.queries());
  }

  #settle(mutation: AnyMutation, result: SdkResult<unknown>, queries: readonly QueryState[]): void {
    if (this.#host.watches(mutation.collection)) {
      const mark = mutation.parsed;
      if (mark === null) {
        return;
      }
      for (const query of queries) {
        if (query.waiting || (query.healthy && (query.position === null || !vectorCovers(query.position, mark.originNode, mark.seq)))) {
          return;
        }
      }
    }
    this.#remove(mutation);
    mutation.finish('settled', result);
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

  #remove(mutation: AnyMutation): void {
    const index = this.#pending.indexOf(mutation);
    if (index >= 0) {
      this.#pending.splice(index, 1);
    }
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
