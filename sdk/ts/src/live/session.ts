import type { CollectionHandle } from '../collection.js';
import { resolveFilter } from '../filter.js';
import type { RequestPath, Transport } from '../http.js';
import { QueryBuilder, toAggregateRequest, toSortSpecs } from '../query.js';
import { hasQueryExpressions } from '../query-body.js';
import { createSdkError, type SdkError } from '../result.js';
import type { AnyCollectionDef, CollectionShape, ShapeOf, UntypedShape } from '../schema.js';
import type { SearchRequest } from '../types.js';
import { LiveConnection } from './connection.js';
import { createEntry, SessionCore, type AnyStore } from './core.js';
import { watchEnvironment } from './environment.js';
import { LiveFrames } from './frames.js';
import type { LiveMutations } from './mutation.js';
import { DEFAULT_SETTLE_TIMEOUT_MS, OptimisticLayer } from './optimistic.js';
import {
  STALE_STREAM_MS,
  invalidInput,
  nonNegative,
  rejectExecution,
  targetName,
  withIncludes,
  withSelect,
  type LiveAggregateOptions,
  type LiveDocOptions,
  type LiveNameOptions,
  type LiveQueryArg,
  type LiveQueryConfigure,
  type LiveQueryOptions,
  type LiveSearchOptions,
  type LiveSessionOptions,
  type Target,
} from './options.js';
import { LiveStore, type LiveQueryHandle, type LiveQueryKind, type LiveStatus } from './store.js';
import type { LiveQueryInput, LiveWatermark } from './wire.js';

export type {
  LiveAggregateOptions,
  LiveDocOptions,
  LiveNameOptions,
  LiveQueryArg,
  LiveQueryConfigure,
  LiveQueryOptions,
  LiveSearchOptions,
  LiveSessionOptions,
} from './options.js';

export class LiveSession {
  readonly #core: SessionCore;
  readonly #layer: OptimisticLayer;
  readonly #connection: LiveConnection;
  #counter = 0;
  #owner: AnyStore | null = null;
  #detach: (() => void) | undefined;
  #unwatch: (() => void) | undefined;

  constructor(transport: Transport, path: (...rest: readonly string[]) => RequestPath, options: LiveSessionOptions = {}) {
    const core = new SessionCore(options);
    this.#core = core;
    this.#layer = new OptimisticLayer({
      transport,
      settleTimeoutMs: nonNegative(options.settleTimeoutMs, DEFAULT_SETTLE_TIMEOUT_MS),
      path: (...rest) => path(...rest),
      watches: (collection) => core.watches(collection),
      queries: () => core.queries(),
      streamId: () => core.streamId,
    });
    const frames = new LiveFrames(core, this.#layer, () => this.#connection.connect());
    this.#connection = new LiveConnection(transport, path, core, frames);
    const signal = options.signal;
    if (signal !== undefined) {
      if (signal.aborted) {
        core.closed = true;
        core.status = 'closed';
      } else {
        const onAbort = (): void => this.close();
        signal.addEventListener('abort', onAbort, { once: true });
        this.#detach = () => signal.removeEventListener('abort', onAbort);
      }
    }
    if (!core.closed && options.autoResync !== false) {
      this.#unwatch = this.#watchEnvironment();
    }
  }

  get mutate(): LiveMutations {
    return this.#layer;
  }

  get status(): LiveStatus {
    return this.#core.status;
  }

  get error(): SdkError | null {
    return this.#core.error;
  }

  get watermark(): LiveWatermark | null {
    return this.#core.watermark;
  }

  get closed(): boolean {
    return this.#core.closed;
  }

  get isClosed(): boolean {
    return this.#core.closed;
  }

  get size(): number {
    return this.#core.entries.size;
  }

  query<TDef extends AnyCollectionDef, TIncluded extends object = {}>(
    collection: TDef,
    input?: LiveQueryArg<ShapeOf<TDef>, TIncluded>,
    options?: LiveNameOptions,
  ): LiveQueryHandle<ShapeOf<TDef>['data'] & TIncluded>;
  query<TShape extends CollectionShape, TIncluded extends object = {}>(
    collection: CollectionHandle<TShape>,
    input?: LiveQueryArg<TShape, TIncluded>,
    options?: LiveNameOptions,
  ): LiveQueryHandle<TShape['data'] & TIncluded>;
  query<TData extends object = Record<string, unknown>, TIncluded extends object = {}>(
    collection: string,
    input?: LiveQueryArg<UntypedShape<TData>, TIncluded>,
    options?: LiveNameOptions,
  ): LiveQueryHandle<TData & TIncluded>;
  query(collection: Target, input?: unknown, options?: LiveNameOptions): LiveQueryHandle<unknown> {
    const name = targetName(collection);
    if (typeof input === 'function') {
      return this.#add(options?.name, 'query', name, this.#fromBuilder(name, input as LiveQueryConfigure<CollectionShape, object>));
    }
    const config = (input ?? {}) as LiveQueryOptions;
    const sort = toSortSpecs(config.sort);
    return this.#add(options?.name ?? config.name, 'query', name, {
      collection: name,
      ...(config.where === undefined ? {} : { where: resolveFilter(config.where) }),
      ...(sort === undefined || sort.length === 0 ? {} : { sort }),
      ...withIncludes(config.include),
      ...withSelect(config.select),
      ...(config.limit === undefined ? {} : { limit: config.limit }),
      total: config.total === true,
    });
  }

  doc<TDef extends AnyCollectionDef>(
    collection: TDef,
    id: string,
    options?: LiveDocOptions<ShapeOf<TDef>['field']>,
  ): LiveQueryHandle<ShapeOf<TDef>['data']>;
  doc<TShape extends CollectionShape>(
    collection: CollectionHandle<TShape>,
    id: string,
    options?: LiveDocOptions<TShape['field']>,
  ): LiveQueryHandle<TShape['data']>;
  doc<TData extends object = Record<string, unknown>>(
    collection: string,
    id: string,
    options?: LiveDocOptions,
  ): LiveQueryHandle<TData>;
  doc(collection: Target, id: string, options?: LiveDocOptions): LiveQueryHandle<unknown> {
    const name = targetName(collection);
    const input: LiveQueryInput = { collection: name, id, ...withIncludes(options?.include), ...withSelect(options?.select) };
    return this.#add(options?.name, 'doc', name, id === '' ? invalidInput('A live document id must not be empty.') : input);
  }

  aggregate<TDef extends AnyCollectionDef, const TGroup extends string = never, const TAs extends string = never>(
    collection: TDef,
    input: LiveAggregateOptions<ShapeOf<TDef>['field'], TGroup, TAs>,
  ): LiveQueryHandle<never, TGroup | TAs>;
  aggregate<TShape extends CollectionShape, const TGroup extends string = never, const TAs extends string = never>(
    collection: CollectionHandle<TShape>,
    input: LiveAggregateOptions<TShape['field'], TGroup, TAs>,
  ): LiveQueryHandle<never, TGroup | TAs>;
  aggregate<const TGroup extends string = never, const TAs extends string = never>(
    collection: string,
    input: LiveAggregateOptions<string, TGroup, TAs>,
  ): LiveQueryHandle<never, TGroup | TAs>;
  aggregate(collection: Target, input: LiveAggregateOptions): LiveQueryHandle<unknown> {
    const name = targetName(collection);
    const aggregate = toAggregateRequest(input);
    if (aggregate.groups !== undefined) {
      return this.#add(input.name, 'aggregate', name, invalidInput('Live aggregates do not support expression groups.'));
    }
    return this.#add(input.name, 'aggregate', name, { collection: name, aggregate });
  }

  search<TDef extends AnyCollectionDef>(
    collection: TDef,
    query: string,
    options?: LiveSearchOptions<ShapeOf<TDef>['field'], ShapeOf<TDef>['relation']>,
  ): LiveQueryHandle<ShapeOf<TDef>['data']>;
  search<TShape extends CollectionShape>(
    collection: CollectionHandle<TShape>,
    query: string,
    options?: LiveSearchOptions<TShape['field'], TShape['relation']>,
  ): LiveQueryHandle<TShape['data']>;
  search<TData extends object = Record<string, unknown>>(
    collection: string,
    query: string,
    options?: LiveSearchOptions,
  ): LiveQueryHandle<TData>;
  search(collection: Target, query: string, options?: LiveSearchOptions): LiveQueryHandle<unknown> {
    const name = targetName(collection);
    const search: SearchRequest = {
      query,
      ...(options?.limit === undefined ? {} : { limit: options.limit }),
      ...(options?.where === undefined ? {} : { where: resolveFilter(options.where) }),
      ...withIncludes(options?.include),
      ...withSelect(options?.select),
    };
    return this.#add(options?.name, 'search', name, { collection: name, search });
  }

  own<T, K extends string>(handle: LiveQueryHandle<T, K>): LiveQueryHandle<T, K> {
    const entry = this.#core.entries.get(handle.name);
    if (entry !== undefined && (entry.store as object) === handle) {
      this.#owner = entry.store;
    }
    return handle;
  }

  reconnect(): void {
    if (!this.#core.closed) {
      this.#connection.connect();
    }
  }

  resync(): void {
    if (!this.#core.closed && this.#core.entries.size > 0) {
      this.#connection.connect();
    }
  }

  close(): void {
    const core = this.#core;
    if (core.closed) {
      return;
    }
    core.closed = true;
    core.status = 'closed';
    this.#connection.close();
    const entries = [...core.entries.values()];
    core.entries.clear();
    for (const entry of entries) {
      clearTimeout(entry.idle);
      entry.store.markClosed(null);
    }
    this.#layer.close(createSdkError('aborted', 'aborted', 'The live session was closed before the write was confirmed.'));
    const detach = this.#detach;
    this.#detach = undefined;
    detach?.();
    const unwatch = this.#unwatch;
    this.#unwatch = undefined;
    unwatch?.();
  }

  #watchEnvironment(): (() => void) | undefined {
    return watchEnvironment(
      () => this.resync(),
      () => {
        const status = this.#core.status;
        if (status === 'reconnecting' || status === 'error' || (status === 'live' && Date.now() - this.#connection.activeAt > STALE_STREAM_MS)) {
          this.resync();
        }
      },
    );
  }

  #fromBuilder(collection: string, configure: LiveQueryConfigure<CollectionShape, object>): LiveQueryInput | SdkError {
    const built: unknown = configure(new QueryBuilder<CollectionShape>(rejectExecution));
    if (!(built instanceof QueryBuilder)) {
      return invalidInput('A live query builder callback must return the query builder.');
    }
    const request = built.toRequest();
    if ((request.offset !== undefined && request.offset > 0) || request.cursor !== undefined) {
      return invalidInput('Live queries do not support offset or cursor paging; use limit instead.');
    }
    if (hasQueryExpressions(request)) {
      return invalidInput('Live queries do not support computed select entries or expression sorts.');
    }
    return {
      collection,
      ...(request.where === undefined ? {} : { where: request.where }),
      ...(request.sort === undefined ? {} : { sort: request.sort }),
      ...(request.include === undefined ? {} : { include: request.include }),
      ...(request.select === undefined ? {} : { select: request.select }),
      ...(request.limit === undefined ? {} : { limit: request.limit }),
      total: request.includeTotal === true,
    };
  }

  #add(requested: string | undefined, kind: LiveQueryKind, collection: string, input: LiveQueryInput | SdkError): LiveQueryHandle<unknown> {
    const entries = this.#core.entries;
    const name = requested !== undefined && requested !== '' ? requested : `q${++this.#counter}`;
    entries.get(name)?.store.close();
    const store: AnyStore = new LiveStore<unknown, string>(this, name, collection, kind, this.#layer, (closing) => this.#release(closing));
    const invalid = 'collection' in input ? null : input;
    if (this.#core.closed) {
      store.markClosed(null);
      return store;
    }
    const query = invalid === null ? (input as LiveQueryInput) : { collection };
    entries.set(name, createEntry(store, query, invalid));
    if (invalid !== null) {
      store.setStatus('error', invalid);
      store.refresh();
      return store;
    }
    this.#connection.schedule();
    return store;
  }

  #release(store: AnyStore): void {
    if (this.#owner === store) {
      this.close();
      return;
    }
    const entries = this.#core.entries;
    const entry = entries.get(store.name);
    if (entry?.store === store) {
      clearTimeout(entry.idle);
      entries.delete(store.name);
      this.#connection.released(entries.size, entry.invalid === null);
      this.#layer.release(store.collection);
    }
    store.markClosed(null);
  }
}
