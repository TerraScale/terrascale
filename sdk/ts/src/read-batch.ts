import { tryQueryGetParams } from './canonical-query.js';
import type { ReadDiagnostics } from './diagnostics.js';
import type { RequestOptions, Transport } from './http.js';
import { abortedError } from './http-errors.js';
import type { ReadCacheMode } from './read-cache.js';
import { createSdkError, fail, ok, type SdkResult } from './result.js';
import type { IncludeSpec, QueryResponse, StoredDocument } from './types.js';

export function joined(values: readonly string[] | undefined): string | undefined {
  return values === undefined || values.length === 0 ? undefined : values.join(',');
}

const documentName = /^[A-Za-z0-9_-]{1,128}$/;

export function canGetSingle(id: string, options?: { readonly include?: readonly string[]; readonly select?: readonly string[] }): boolean {
  const select = options?.select;
  return !options?.include?.length && documentName.test(id)
    && (!select?.length || (select.length <= 8 && select.every(field => typeof field === 'string' && documentName.test(field))));
}

export function singleBatch<T>(result: SdkResult<T>, count: number): SdkResult<readonly (T | null)[]> {
  if (!result.ok && (result.error.status !== 404 || result.error.code !== 'document_not_found')) return result;
  return ok(new Array<T | null>(count).fill(result.ok ? result.data : null));
}

export function areBatchSimpleTokens(values: readonly string[] | undefined): boolean {
  if (values === undefined) {
    return true;
  }
  for (const value of values) {
    if (value.length === 0 || value.trim() !== value || value.includes(',')) {
      return false;
    }
  }
  return true;
}

export function requestOptionsWithSignal(
  options: RequestOptions | undefined,
  signal: AbortSignal | undefined,
): RequestOptions | undefined {
  if (options === undefined && signal === undefined) {
    return undefined;
  }
  const result: {
    signal?: AbortSignal;
    timeoutMs?: number | null;
    progressTimeoutMs?: number | null;
    maxAttempts?: number;
    headers?: HeadersInit;
    cache?: NonNullable<RequestOptions['cache']>;
  } = {};
  if (signal !== undefined) {
    result.signal = signal;
  }
  if (options?.timeoutMs !== undefined) {
    result.timeoutMs = options.timeoutMs;
  }
  if (options?.progressTimeoutMs !== undefined) {
    result.progressTimeoutMs = options.progressTimeoutMs;
  }
  if (options?.maxAttempts !== undefined) {
    result.maxAttempts = options.maxAttempts;
  }
  if (options?.headers !== undefined) {
    result.headers = options.headers;
  }
  if (options?.cache !== undefined) {
    result.cache = options.cache;
  }
  return Object.keys(result).length === 0 ? undefined : result;
}

export interface ReadBatchingOptions {
  readonly enabled?: boolean | undefined;
  readonly windowMs?: number | undefined;
  readonly maxBatchSize?: number | undefined;
  readonly preferGet?: boolean | undefined;
}

export const DEFAULT_READ_BATCH_WINDOW_MS = 0;
export const MAX_READ_BATCH_SIZE = 500;
export const DEFAULT_READ_BATCH_MAX_SIZE = MAX_READ_BATCH_SIZE;

export interface BatchCallerSpec {
  readonly collectionName: string;
  readonly documentsPath: string;
  readonly id: string;
  readonly docPath: string;
  readonly include: readonly string[] | undefined;
  readonly select: readonly string[] | undefined;
  readonly includeKey: string;
  readonly selectKey: string;
  readonly timeoutMs: number | null | undefined;
  readonly maxAttempts: number | undefined;
  readonly cacheMode: ReadCacheMode;
  readonly signal: AbortSignal | undefined;
  readonly bookmarkRaw: string | null;
  readonly executeSingle: (signal: AbortSignal | undefined) => Promise<SdkResult<StoredDocument<unknown>>>;
  readonly executeMany: (
    ids: readonly string[],
    signal: AbortSignal | undefined,
  ) => Promise<{ readonly result: SdkResult<QueryResponse<unknown>>; readonly onMissingId?: ((id: string) => void) | undefined }>;
  readonly routeKey: string;
}

interface QueuedCaller {
  readonly id: string;
  readonly docPath: string;
  readonly signal: AbortSignal | undefined;
  readonly routeKey: string;
  readonly executeSingle: (signal: AbortSignal | undefined) => Promise<SdkResult<StoredDocument<unknown>>>;
  readonly resolve: (result: SdkResult<StoredDocument<unknown>>) => void;
  settled: boolean;
  onAbort: (() => void) | null;
}

type CallerGroup = [QueuedCaller, ...QueuedCaller[]];

interface BatchBucket {
  readonly key: string;
  readonly collectionName: string;
  readonly include: readonly string[] | undefined;
  readonly select: readonly string[] | undefined;
  readonly cacheMode: ReadCacheMode;
  readonly bookmarkRaw: string | null;
  readonly executeMany: BatchCallerSpec['executeMany'];
  readonly callers: QueuedCaller[];
  readonly uniqueIds: Set<string>;
  timer: ReturnType<typeof setTimeout> | undefined;
  scheduled: boolean;
  flushed: boolean;
}

function resolveMaxBatchSize(value: number | undefined): number {
  if (value === undefined || !Number.isFinite(value)) {
    return DEFAULT_READ_BATCH_MAX_SIZE;
  }
  const integer = Math.floor(value);
  if (integer < 2) {
    return 2;
  }
  return Math.min(MAX_READ_BATCH_SIZE, integer);
}

function resolveWindowMs(value: number | undefined): number {
  if (value === undefined || !Number.isFinite(value) || value <= 0) {
    return DEFAULT_READ_BATCH_WINDOW_MS;
  }
  return Math.floor(value);
}

function cloneDocument<T>(doc: StoredDocument<T>): StoredDocument<T> {
  return structuredClone(doc);
}

function documentNotFoundError(collectionName: string, id: string): SdkResult<never> {
  return fail(
    createSdkError('http', 'document_not_found', `Document '${id}' not found in '${collectionName}'.`, 404, undefined, {
      retryable: false,
    }),
  );
}

function fitsGetManyChunk(
  ids: readonly string[],
  includeSpecs: readonly IncludeSpec[] | undefined,
  select: readonly string[] | undefined,
): boolean {
  return (
    tryQueryGetParams({
      where: { op: 'In', field: 'id', value: [...ids] },
      limit: ids.length,
      includeTotal: false,
      ...(includeSpecs === undefined || includeSpecs.length === 0 ? {} : { include: includeSpecs }),
      ...(select === undefined || select.length === 0 ? {} : { select: [...select] }),
    }) !== null
  );
}

function chunkIdsForGetMany(
  sortedIds: readonly string[],
  include: readonly string[] | undefined,
  select: readonly string[] | undefined,
  maxBatchSize: number,
): string[][] {
  const limit = Math.min(MAX_READ_BATCH_SIZE, maxBatchSize);
  const includeSpecs = include === undefined || include.length === 0 ? undefined : include.map((relation) => ({ relation }));
  if (sortedIds.length <= limit && fitsGetManyChunk(sortedIds, includeSpecs, select)) {
    return [sortedIds.slice()];
  }
  const chunks: string[][] = [];
  let cursor = 0;
  while (cursor < sortedIds.length) {
    const maxEnd = Math.min(sortedIds.length, cursor + limit);
    if (maxEnd - cursor <= 1) {
      chunks.push(sortedIds.slice(cursor, maxEnd));
      cursor = maxEnd;
      continue;
    }
    if (fitsGetManyChunk(sortedIds.slice(cursor, maxEnd), includeSpecs, select)) {
      chunks.push(sortedIds.slice(cursor, maxEnd));
      cursor = maxEnd;
      continue;
    }
    if (!fitsGetManyChunk(sortedIds.slice(cursor, cursor + 2), includeSpecs, select)) {
      chunks.push(sortedIds.slice(cursor, maxEnd));
      cursor = maxEnd;
      continue;
    }
    let low = 2;
    let high = maxEnd - cursor;
    while (low < high) {
      const mid = (low + high + 1) >> 1;
      if (fitsGetManyChunk(sortedIds.slice(cursor, cursor + mid), includeSpecs, select)) {
        low = mid;
      } else {
        high = mid - 1;
      }
    }
    chunks.push(sortedIds.slice(cursor, cursor + low));
    cursor += low;
  }
  return chunks;
}

function settleCaller(caller: QueuedCaller, result: SdkResult<StoredDocument<unknown>>): void {
  if (caller.settled) {
    return;
  }
  caller.settled = true;
  if (caller.onAbort !== null && caller.signal !== undefined) {
    caller.signal.removeEventListener('abort', caller.onAbort);
    caller.onAbort = null;
  }
  caller.resolve(result);
}

function bindSharedAbort(callers: readonly QueuedCaller[]): {
  readonly controller: AbortController | null;
  readonly cleanup: () => void;
} {
  let hasSignal = false;
  for (const caller of callers) {
    if (caller.signal !== undefined) {
      hasSignal = true;
      break;
    }
  }
  if (!hasSignal) {
    return { controller: null, cleanup: () => undefined };
  }
  const controller = new AbortController();
  const cleanups: (() => void)[] = [];
  const checkAllAborted = (reason: unknown): void => {
    for (const caller of callers) {
      if (!caller.settled) {
        return;
      }
    }
    if (!controller.signal.aborted) {
      controller.abort(reason);
    }
  };
  for (const caller of callers) {
    const signal = caller.signal;
    if (signal === undefined) {
      continue;
    }
    if (signal.aborted) {
      settleCaller(caller, fail(abortedError(signal.reason)));
      continue;
    }
    const onAbort = (): void => {
      settleCaller(caller, fail(abortedError(signal.reason)));
      checkAllAborted(signal.reason);
    };
    signal.addEventListener('abort', onAbort, { once: true });
    cleanups.push(() => signal.removeEventListener('abort', onAbort));
  }
  checkAllAborted(undefined);
  return {
    controller,
    cleanup: () => {
      for (const remove of cleanups) {
        remove();
      }
    },
  };
}

export class ReadBatcher {
  readonly #windowMs: number;
  readonly #preferGet: boolean;
  readonly #maxBatchSize: number;
  readonly #diagnostics: ReadDiagnostics;
  readonly #transport: Transport;
  readonly #buckets = new Map<string, BatchBucket>();

  constructor(options: ReadBatchingOptions, diagnostics: ReadDiagnostics, transport: Transport) {
    this.#transport = transport;
    this.#preferGet = options.preferGet === true;
    this.#windowMs = resolveWindowMs(options.windowMs);
    this.#maxBatchSize = resolveMaxBatchSize(options.maxBatchSize);
    this.#diagnostics = diagnostics;
  }

  enqueue<T>(spec: BatchCallerSpec): Promise<SdkResult<StoredDocument<T>>> {
    if (spec.signal?.aborted === true) {
      return Promise.resolve(fail(abortedError(spec.signal.reason)));
    }
    const key = [
      this.#transport.sessionRevision,
      this.#transport.authEpoch,
      spec.documentsPath,
      spec.includeKey,
      spec.selectKey,
      spec.timeoutMs === undefined ? '' : String(spec.timeoutMs),
      spec.maxAttempts === undefined ? '' : String(spec.maxAttempts),
      spec.cacheMode,
      spec.bookmarkRaw ?? '',
    ].join('\0');

    let bucket = this.#buckets.get(key);
    if (bucket === undefined) {
      bucket = {
        key,
        collectionName: spec.collectionName,
        include: spec.include,
        select: spec.select,
        cacheMode: spec.cacheMode,
        bookmarkRaw: spec.bookmarkRaw,
        executeMany: spec.executeMany,
        callers: [],
        uniqueIds: new Set<string>(),
        timer: undefined,
        scheduled: false,
        flushed: false,
      };
      this.#buckets.set(key, bucket);
    }

    return new Promise<SdkResult<StoredDocument<T>>>((resolve) => {
      const caller: QueuedCaller = {
        id: spec.id,
        docPath: spec.docPath,
        signal: spec.signal,
        routeKey: spec.routeKey,
        executeSingle: spec.executeSingle,
        resolve: resolve as (result: SdkResult<StoredDocument<unknown>>) => void,
        settled: false,
        onAbort: null,
      };
      const targetBucket = bucket;
      if (spec.signal !== undefined) {
        const onAbort = (): void => {
          settleCaller(caller, fail(abortedError(spec.signal?.reason)));
          this.#pruneBucket(targetBucket);
        };
        caller.onAbort = onAbort;
        spec.signal.addEventListener('abort', onAbort, { once: true });
      }
      targetBucket.callers.push(caller);
      targetBucket.uniqueIds.add(spec.id);
      if (targetBucket.uniqueIds.size >= this.#maxBatchSize) {
        this.#flushBucket(targetBucket);
        return;
      }
      if (!targetBucket.scheduled) {
        targetBucket.scheduled = true;
        if (this.#windowMs === 0) {
          queueMicrotask(() => this.#flushBucket(targetBucket));
        } else {
          targetBucket.timer = setTimeout(() => {
            targetBucket.timer = undefined;
            this.#flushBucket(targetBucket);
          }, this.#windowMs);
        }
      }
    });
  }

  flushAll(): void {
    if (this.#buckets.size === 0) {
      return;
    }
    const pending = [...this.#buckets.values()];
    for (const bucket of pending) {
      this.#flushBucket(bucket);
    }
  }

  #pruneBucket(bucket: BatchBucket): void {
    if (bucket.flushed) {
      return;
    }
    let remaining = 0;
    for (const caller of bucket.callers) {
      if (!caller.settled) {
        remaining++;
      }
    }
    if (remaining === 0) {
      bucket.flushed = true;
      if (bucket.timer !== undefined) {
        clearTimeout(bucket.timer);
        bucket.timer = undefined;
      }
      this.#buckets.delete(bucket.key);
    }
  }

  #flushBucket(bucket: BatchBucket): void {
    if (bucket.flushed) {
      return;
    }
    bucket.flushed = true;
    if (bucket.timer !== undefined) {
      clearTimeout(bucket.timer);
      bucket.timer = undefined;
    }
    this.#buckets.delete(bucket.key);

    const byId = new Map<string, CallerGroup>();
    let activeCount = 0;
    for (const caller of bucket.callers) {
      if (caller.onAbort !== null && caller.signal !== undefined) {
        caller.signal.removeEventListener('abort', caller.onAbort);
        caller.onAbort = null;
      }
      if (caller.settled) {
        continue;
      }
      if (caller.signal?.aborted === true) {
        settleCaller(caller, fail(abortedError(caller.signal.reason)));
        continue;
      }
      activeCount++;
      const group = byId.get(caller.id);
      if (group === undefined) {
        byId.set(caller.id, [caller]);
      } else {
        group.push(caller);
      }
    }
    if (activeCount === 0) {
      return;
    }
    this.#diagnostics.recordLogicalRead(activeCount);
    if (this.#transport.hasReadCache && bucket.bookmarkRaw === null && bucket.cacheMode === 'default' && byId.size > 1) {
      void this.#dispatchWithCache(bucket, byId);
      return;
    }
    this.#dispatchGroups(bucket, byId);
  }

  async #dispatchWithCache(bucket: BatchBucket, byId: Map<string, CallerGroup>): Promise<void> {
    const transport = this.#transport;
    const { sessionRevision, authEpoch, writeGeneration } = transport;
    const routes = Array.from(byId.values(), callers => callers[0].routeKey);
    const hits = await transport.tryLookupCachedReads<StoredDocument<unknown>>(routes);
    if (sessionRevision !== transport.sessionRevision || authEpoch !== transport.authEpoch) {
      for (const callers of byId.values()) {
        for (const caller of callers) settleCaller(caller, fail(abortedError(caller.signal?.reason)));
      }
      return;
    }
    const current = writeGeneration === transport.writeGeneration;
    const remaining = new Map<string, QueuedCaller[]>();
    let index = 0;
    for (const [id, callers] of byId) {
      const first = callers[0];
      const hit = current ? hits?.[index] ?? null : null;
      index++;
      if (hit !== null) {
        let delivered = 0;
        for (let i = 0; i < callers.length; i++) {
          const caller = callers[i];
          if (caller === undefined || caller.settled) {
            continue;
          }
          if (caller.signal?.aborted === true) {
            settleCaller(caller, fail(abortedError(caller.signal.reason)));
            continue;
          }
          settleCaller(caller, ok(delivered === 0 ? hit : cloneDocument(hit)));
          delivered++;
        }
        if (delivered > 1) {
          this.#diagnostics.recordCoalesced('batch', first.docPath, delivered - 1);
        }
      } else {
        const live = callers.filter((caller) => {
          if (caller.settled) {
            return false;
          }
          if (caller.signal?.aborted === true) {
            settleCaller(caller, fail(abortedError(caller.signal.reason)));
            return false;
          }
          return true;
        });
        if (live.length > 0) {
          remaining.set(id, live);
        }
      }
    }
    if (remaining.size > 0) {
      this.#dispatchGroups(bucket, remaining);
    }
  }

  #dispatchGroups(bucket: BatchBucket, byId: Map<string, QueuedCaller[]>): void {
    if (byId.size === 1) {
      const entry = byId.entries().next().value;
      if (entry !== undefined) {
        this.#dispatchSingle(entry[1]);
      }
      return;
    }
    const sortedIds = [...byId.keys()].sort();
    const chunks = this.#preferGet || bucket.include !== undefined
      ? chunkIdsForGetMany(sortedIds, bucket.include, bucket.select, this.#maxBatchSize)
      : [sortedIds];
    let totalCallers = 0;
    for (const group of byId.values()) {
      totalCallers += group.length;
    }
    this.#diagnostics.recordBatch(bucket.collectionName, totalCallers, sortedIds.length, chunks.length);
    for (const chunkIds of chunks) {
      if (chunkIds.length === 1) {
        const onlyId = chunkIds[0];
        const group = onlyId === undefined ? undefined : byId.get(onlyId);
        if (group !== undefined) {
          this.#dispatchSingle(group, false);
        }
        continue;
      }
      this.#dispatchManyChunk(bucket, chunkIds, byId);
    }
  }

  #dispatchSingle(callers: readonly QueuedCaller[], recordCoalesce = true): void {
    const first = callers[0];
    if (first === undefined) {
      return;
    }
    if (callers.length === 1) {
      void first.executeSingle(first.signal).then((result) => settleCaller(first, result));
      return;
    }
    if (recordCoalesce) {
      this.#diagnostics.recordCoalesced('batch', first.docPath, callers.length - 1);
    }
    const { controller, cleanup } = bindSharedAbort(callers);
    if (controller?.signal.aborted === true) {
      cleanup();
      return;
    }
    void first.executeSingle(controller?.signal).then((result) => {
      cleanup();
      let delivered = 0;
      for (const caller of callers) {
        if (caller.settled) {
          continue;
        }
        if (result.ok) {
          settleCaller(caller, ok(delivered === 0 ? result.data : cloneDocument(result.data)));
          delivered++;
        } else {
          settleCaller(caller, result);
        }
      }
    });
  }

  #dispatchManyChunk(
    bucket: BatchBucket,
    chunkIds: readonly string[],
    byId: ReadonlyMap<string, QueuedCaller[]>,
  ): void {
    const chunkCallers: QueuedCaller[] = [];
    for (const id of chunkIds) {
      const group = byId.get(id);
      if (group !== undefined) {
        for (const caller of group) {
          chunkCallers.push(caller);
        }
      }
    }
    const { controller, cleanup } = bindSharedAbort(chunkCallers);
    if (controller?.signal.aborted === true) {
      cleanup();
      return;
    }
    void bucket.executeMany(chunkIds, controller?.signal).then(({ result, onMissingId }) => {
      cleanup();
      if (!result.ok) {
        for (const caller of chunkCallers) {
          settleCaller(caller, result);
        }
        return;
      }
      const docsById = new Map<string, StoredDocument<unknown>>();
      for (const item of result.data.items) {
        docsById.set(item.id, item);
      }
      for (const id of chunkIds) {
        const group = byId.get(id);
        if (group === undefined) {
          continue;
        }
        const doc = docsById.get(id);
        if (doc === undefined) {
          onMissingId?.(id);
          const notFound = documentNotFoundError(bucket.collectionName, id);
          for (const caller of group) {
            settleCaller(caller, notFound);
          }
          continue;
        }
        let delivered = 0;
        for (const caller of group) {
          if (caller.settled) {
            continue;
          }
          settleCaller(caller, ok(delivered === 0 ? doc : cloneDocument(doc)));
          delivered++;
        }
      }
    });
  }
}

export function createReadBatcher(
  option: boolean | ReadBatchingOptions | undefined,
  diagnostics: ReadDiagnostics,
  transport: Transport,
): ReadBatcher | null {
  if (option === false) {
    return null;
  }
  if (option === undefined || option === true) {
    return new ReadBatcher({}, diagnostics, transport);
  }
  if (option.enabled === false) {
    return null;
  }
  return new ReadBatcher(option, diagnostics, transport);
}
