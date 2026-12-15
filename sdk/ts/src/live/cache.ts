import type { CollectionHandle } from '../collection.js';
import { resolveFilter, type FilterInput } from '../filter.js';
import type { RequestOptions } from '../http.js';
import type { QueryBuilder } from '../query.js';
import { reportCallbackError } from '../report.js';
import type { AnyCollectionDef, CollectionShape } from '../schema.js';
import type { DeletedResponse, StoredDocument } from '../types.js';
import { identityOf, ownsWatch, sameLiveCacheIdentity, watchCacheError, watchSourceOf, type LiveCacheIdentity } from './identity.js';
import type { LiveCollectionRef, LiveInsertOptions, LiveMutation, LiveMutations, LiveUpdateOptions } from './mutation.js';
import { OptimisticLayer } from './optimistic.js';
import {
  nonNegative,
  targetName,
  type LiveAggregateOptions,
  type LiveDocOptions,
  type LiveNameOptions,
  type LiveQueryOptions,
  type LiveSearchOptions,
  type LiveSessionOptions,
} from './options.js';
import type { LiveSession } from './session.js';
import type { LiveQueryHandle } from './store.js';

export const DEFAULT_LIVE_CACHE_GRACE_MS = 300;

export const DEFAULT_MAX_QUERIES_PER_SESSION = 16;

export interface LiveCacheDatabase {
  live(options?: LiveSessionOptions): LiveSession;
}

export interface LiveCacheOptions extends LiveSessionOptions {
  readonly graceMs?: number;
  readonly maxQueriesPerSession?: number;
}

export interface CachedLiveSubscription<T = Record<string, unknown>, K extends string = string> {
  readonly key: string;
  readonly handle: LiveQueryHandle<T, K>;
  retain(): () => void;
}

export type LiveCacheTarget<TShape extends CollectionShape = CollectionShape> = AnyCollectionDef | CollectionHandle<TShape> | string;

type AnyHandle = LiveQueryHandle<unknown, string>;

type AnySubscription = CachedLiveSubscription<unknown, string>;

function subscription(key: string, handle: AnyHandle, retain: () => () => void): AnySubscription {
  return { key, handle, retain };
}

interface Pool {
  readonly session: LiveSession;
  inflight: number;
}

interface Entry {
  readonly key: string;
  readonly collection: string;
  readonly handle: AnyHandle;
  readonly pool: Pool;
  readonly subscription: AnySubscription;
  refs: number;
  timer: ReturnType<typeof setTimeout> | undefined;
  disposed: boolean;
}

const NOOP = (): void => undefined;

const functionIds = new WeakMap<object, number>();

let nextFunctionId = 0;

function functionId(fn: object): number {
  let id = functionIds.get(fn);
  if (id === undefined) {
    id = ++nextFunctionId;
    functionIds.set(fn, id);
  }
  return id;
}

const weakSymbolIds = new WeakMap<object, number>();

const strongSymbolIds = new Map<symbol, number>();

let nextSymbolId = 0;

function symbolId(value: symbol): string {
  const registered = Symbol.keyFor(value);
  if (registered !== undefined) {
    return `#symbol.for(${JSON.stringify(registered)})`;
  }
  const key = value as unknown as object;
  let id: number | undefined;
  try {
    id = weakSymbolIds.get(key);
    if (id === undefined) {
      id = ++nextSymbolId;
      weakSymbolIds.set(key, id);
    }
  } catch {
    id = strongSymbolIds.get(value);
    if (id === undefined) {
      id = ++nextSymbolId;
      strongSymbolIds.set(value, id);
    }
  }
  return `#symbol${id}`;
}

function sortedJoin(parts: string[]): string {
  parts.sort();
  return parts.join(',');
}

function canonical(value: unknown, stack: object[]): string {
  switch (typeof value) {
    case 'string':
      return JSON.stringify(value);
    case 'number':
      return Number.isFinite(value) ? String(value) : `#${String(value)}`;
    case 'boolean':
      return value ? 'true' : 'false';
    case 'bigint':
      return `${value.toString()}n`;
    case 'undefined':
      return '#undefined';
    case 'symbol':
      return symbolId(value);
    case 'function':
      return `#fn${functionId(value)}`;
    default:
      break;
  }
  if (value === null) {
    return 'null';
  }
  const object = value as object;
  if (object instanceof Date) {
    const time = object.getTime();
    return Number.isNaN(time) ? '#invalid-date' : JSON.stringify(object.toISOString());
  }
  if (object instanceof RegExp) {
    return `#re(${JSON.stringify(String(object))})`;
  }
  if (stack.includes(object)) {
    return '#cycle';
  }
  stack.push(object);
  try {
    if (Array.isArray(object)) {
      let text = '[';
      for (let index = 0; index < object.length; index++) {
        if (index > 0) {
          text += ',';
        }
        text += canonical(object[index], stack);
      }
      return `${text}]`;
    }
    if (object instanceof Map) {
      const entries: string[] = [];
      for (const [key, item] of object) {
        entries.push(`${canonical(key, stack)}=>${canonical(item, stack)}`);
      }
      return `#map{${sortedJoin(entries)}}`;
    }
    if (object instanceof Set) {
      const members: string[] = [];
      for (const item of object) {
        members.push(canonical(item, stack));
      }
      return `#set[${sortedJoin(members)}]`;
    }
    const toJSON: unknown = (object as { readonly toJSON?: unknown }).toJSON;
    if (typeof toJSON === 'function') {
      return canonical((toJSON as (this: object) => unknown).call(object), stack);
    }
    const record = object as Readonly<Record<string, unknown>>;
    const keys = Object.keys(record).sort();
    let text = '{';
    let first = true;
    for (const key of keys) {
      const item = record[key];
      if (item === undefined) {
        continue;
      }
      if (!first) {
        text += ',';
      }
      first = false;
      text += `${JSON.stringify(key)}:${canonical(item, stack)}`;
    }
    return `${text}}`;
  } finally {
    stack.pop();
  }
}

export function canonicalKey(kind: string, collection: string, payload?: unknown): string {
  const head = `${JSON.stringify(kind)}:${JSON.stringify(collection)}`;
  return payload === undefined ? head : `${head}:${canonical(payload, [])}`;
}

function withoutName<T extends LiveNameOptions>(options: T | undefined): Omit<T, 'name'> | undefined {
  if (options === undefined || !Object.hasOwn(options, 'name')) {
    return options;
  }
  const { name: _name, ...rest } = options;
  return rest;
}

function keyPayload(options: object | undefined, extra?: Readonly<Record<string, unknown>>): unknown {
  const where = options === undefined ? undefined : (options as { readonly where?: unknown }).where;
  if (where === undefined) {
    return extra === undefined ? options : { ...options, ...extra };
  }
  let resolved: unknown = where;
  try {
    resolved = resolveFilter(where as FilterInput);
  } catch {
    resolved = where;
  }
  return { ...options, ...extra, where: resolved };
}

function unref(timer: ReturnType<typeof setTimeout>): void {
  (timer as { unref?: () => void }).unref?.();
}

class CacheMutations implements LiveMutations {
  readonly #route: (collection: string, into: readonly object[] | undefined) => Pool;
  readonly #track: (pool: Pool, collection: string, mutation: LiveMutation<unknown>) => void;

  constructor(
    route: (collection: string, into: readonly object[] | undefined) => Pool,
    track: (pool: Pool, collection: string, mutation: LiveMutation<unknown>) => void,
  ) {
    this.#route = route;
    this.#track = track;
  }

  insert<T extends object = Record<string, unknown>>(
    collection: LiveCollectionRef,
    data: T,
    options?: LiveInsertOptions,
  ): LiveMutation<StoredDocument<T>> {
    const name = targetName(collection);
    const pool = this.#route(name, options?.into);
    const mutation = pool.session.mutate.insert(collection, data, options);
    this.#track(pool, name, mutation);
    return mutation;
  }

  update<T extends object = Record<string, unknown>>(
    collection: LiveCollectionRef,
    id: string,
    patch: Partial<T>,
    options?: LiveUpdateOptions,
  ): LiveMutation<StoredDocument<T>> {
    const name = targetName(collection);
    const pool = this.#route(name, undefined);
    const mutation = pool.session.mutate.update<T>(collection, id, patch, options);
    this.#track(pool, name, mutation);
    return mutation;
  }

  delete(collection: LiveCollectionRef, id: string, options?: RequestOptions): LiveMutation<DeletedResponse> {
    const name = targetName(collection);
    const pool = this.#route(name, undefined);
    const mutation = pool.session.mutate.delete(collection, id, options);
    this.#track(pool, name, mutation);
    return mutation;
  }
}

export class LiveQueryCache {
  readonly #database: LiveCacheDatabase;
  readonly #sessionOptions: LiveSessionOptions;
  readonly #graceMs: number;
  readonly #capacity: number;
  readonly #entries = new Map<string, Entry>();
  readonly #pools: Pool[] = [];
  readonly #listeners = new Map<string, Set<() => void>>();
  readonly #mutations: CacheMutations;
  readonly #identity: LiveCacheIdentity | undefined;
  #revision: number | undefined;
  #closed = false;
  #detach: (() => void) | undefined;

  constructor(database: LiveCacheDatabase, options: LiveCacheOptions = {}) {
    const { graceMs, maxQueriesPerSession, ...sessionOptions } = options;
    this.#database = database;
    this.#identity = identityOf(database);
    this.#revision = this.#identity?.revision();
    this.#sessionOptions = sessionOptions;
    this.#graceMs = nonNegative(graceMs, DEFAULT_LIVE_CACHE_GRACE_MS);
    this.#capacity =
      maxQueriesPerSession !== undefined && Number.isFinite(maxQueriesPerSession) && maxQueriesPerSession >= 1
        ? Math.floor(maxQueriesPerSession)
        : DEFAULT_MAX_QUERIES_PER_SESSION;
    this.#mutations = new CacheMutations(
      (collection, into) => this.#route(collection, into),
      (pool, collection, mutation) => this.#track(pool, collection, mutation),
    );
    const signal = sessionOptions.signal;
    if (signal !== undefined) {
      if (signal.aborted) {
        this.#closed = true;
      } else {
        const onAbort = (): void => this.close();
        signal.addEventListener('abort', onAbort, { once: true });
        this.#detach = () => signal.removeEventListener('abort', onAbort);
      }
    }
  }

  get mutate(): LiveMutations {
    return this.#mutations;
  }

  get isClosed(): boolean {
    return this.#closed;
  }

  get size(): number {
    return this.#entries.size;
  }

  acquireQuery<TShape extends CollectionShape, TIncluded extends object = {}>(
    target: LiveCacheTarget<TShape>,
    options?: LiveQueryOptions<TShape['field'], TShape['relation']>,
    keyOverride?: string,
  ): CachedLiveSubscription<TShape['data'] & TIncluded, string> {
    const collection = targetName(target);
    const config = withoutName(options) as LiveQueryOptions | undefined;
    const key = keyOverride ?? canonicalKey('query', collection, keyPayload(config));
    const subscription = this.#acquire(key, collection, (session) => session.query(collection, config));
    return subscription as unknown as CachedLiveSubscription<TShape['data'] & TIncluded, string>;
  }

  acquireDoc<TShape extends CollectionShape>(
    target: LiveCacheTarget<TShape>,
    id: string,
    options?: LiveDocOptions<TShape['field']>,
    keyOverride?: string,
  ): CachedLiveSubscription<TShape['data'], string> {
    const collection = targetName(target);
    const config = withoutName(options) as LiveDocOptions | undefined;
    const key = keyOverride ?? canonicalKey('doc', collection, keyPayload(config, { id }));
    const subscription = this.#acquire(key, collection, (session) => session.doc(collection, id, config));
    return subscription as unknown as CachedLiveSubscription<TShape['data'], string>;
  }

  acquireAggregate<TShape extends CollectionShape, TGroup extends string = string, TAs extends string = string>(
    target: LiveCacheTarget<TShape>,
    options: LiveAggregateOptions<TShape['field'], TGroup, TAs>,
    keyOverride?: string,
  ): CachedLiveSubscription<never, TGroup | TAs> {
    const collection = targetName(target);
    const config = withoutName(options) as LiveAggregateOptions;
    const key = keyOverride ?? canonicalKey('aggregate', collection, keyPayload(config));
    const subscription = this.#acquire(key, collection, (session) => session.aggregate(collection, config));
    return subscription as unknown as CachedLiveSubscription<never, TGroup | TAs>;
  }

  acquireSearch<TShape extends CollectionShape>(
    target: LiveCacheTarget<TShape>,
    queryText: string,
    options?: LiveSearchOptions<TShape['field'], TShape['relation']>,
    keyOverride?: string,
  ): CachedLiveSubscription<TShape['data'], string> {
    const collection = targetName(target);
    const config = withoutName(options) as LiveSearchOptions | undefined;
    const key = keyOverride ?? canonicalKey('search', collection, keyPayload(config, { query: queryText }));
    const subscription = this.#acquire(key, collection, (session) => session.search(collection, queryText, config));
    return subscription as unknown as CachedLiveSubscription<TShape['data'], string>;
  }

  acquireWatch<TShape extends CollectionShape, TIncluded extends object = {}>(
    builder: QueryBuilder<TShape, TIncluded>,
    keyOverride?: string,
  ): CachedLiveSubscription<TShape['data'] & TIncluded, string> {
    const source = builder[watchSourceOf];
    if (source === undefined || !this[ownsWatch](source)) {
      throw watchCacheError(source?.collection);
    }
    const key = keyOverride ?? source.key(builder);
    const subscription = this.#acquire(key, source.collection, (session) => source.open(session, builder));
    return subscription as unknown as CachedLiveSubscription<TShape['data'] & TIncluded, string>;
  }

  [ownsWatch](source: { readonly database: LiveCacheDatabase; readonly identity: LiveCacheIdentity }): boolean {
    const own = this.#identity;
    return this.#database === source.database || (own !== undefined && sameLiveCacheIdentity(own, source.identity));
  }

  invalidateCollection(collection: string): void {
    if (this.#closed) {
      return;
    }
    let stale: Set<Pool> | undefined;
    for (const entry of this.#entries.values()) {
      if (entry.collection !== collection || entry.disposed) {
        continue;
      }
      const session = entry.pool.session;
      if (!session.closed && (session.status === 'reconnecting' || session.status === 'error')) {
        (stale ??= new Set()).add(entry.pool);
      }
    }
    if (stale !== undefined) {
      for (const pool of stale) {
        pool.session.resync();
      }
    }
    const listeners = this.#listeners.get(collection);
    if (listeners === undefined || listeners.size === 0) {
      return;
    }
    for (const listener of Array.from(listeners)) {
      try {
        listener();
      } catch (cause) {
        reportCallbackError(cause);
      }
    }
  }

  onInvalidate(collection: string, listener: () => void): () => void {
    if (this.#closed) {
      return NOOP;
    }
    let listeners = this.#listeners.get(collection);
    if (listeners === undefined) {
      listeners = new Set();
      this.#listeners.set(collection, listeners);
    }
    const wrapped = (): void => listener();
    listeners.add(wrapped);
    let active = true;
    return () => {
      if (!active) {
        return;
      }
      active = false;
      const current = this.#listeners.get(collection);
      if (current === undefined) {
        return;
      }
      current.delete(wrapped);
      if (current.size === 0) {
        this.#listeners.delete(collection);
      }
    };
  }

  queryHandles(collection: string): readonly LiveQueryHandle<unknown>[] {
    const handles: LiveQueryHandle<unknown>[] = [];
    for (const entry of this.#entries.values()) {
      if (entry.collection === collection && !entry.disposed && entry.handle.kind === 'query' && !entry.handle.closed) {
        handles.push(entry.handle);
      }
    }
    return handles;
  }

  resyncAll(): void {
    if (this.#closed) {
      return;
    }
    for (const pool of this.#pools) {
      pool.session.resync();
    }
  }

  close(): void {
    if (this.#closed) {
      return;
    }
    this.#closed = true;
    const detach = this.#detach;
    this.#detach = undefined;
    detach?.();
    for (const pool of this.#detachPools()) {
      pool.session.close();
    }
    this.#listeners.clear();
  }

  #detachPools(): Pool[] {
    for (const entry of this.#entries.values()) {
      entry.disposed = true;
      entry.refs = 0;
      if (entry.timer !== undefined) {
        clearTimeout(entry.timer);
        entry.timer = undefined;
      }
    }
    this.#entries.clear();
    return this.#pools.splice(0);
  }

  #renew(): void {
    const revision = this.#identity?.revision();
    if (revision === this.#revision) {
      return;
    }
    this.#revision = revision;
    if (this.#closed) {
      return;
    }
    const stale = this.#detachPools();
    queueMicrotask(() => {
      for (const pool of stale) {
        pool.session.close();
      }
    });
  }

  #acquire(key: string, collection: string, open: (session: LiveSession) => AnyHandle): AnySubscription {
    this.#renew();
    const existing = this.#entries.get(key);
    if (existing !== undefined) {
      if (!existing.handle.closed && !existing.pool.session.closed) {
        if (existing.refs === 0) {
          this.#arm(existing);
        }
        return existing.subscription;
      }
      this.#dispose(existing);
    }
    if (this.#closed) {
      const session = this.#database.live({ ...this.#sessionOptions, autoResync: false });
      session.close();
      return subscription(key, open(session), () => NOOP);
    }
    const pool = this.#pool();
    const handle = open(pool.session);
    const entry: Entry = {
      key,
      collection,
      handle,
      pool,
      subscription: subscription(key, handle, () => this.#retain(entry)),
      refs: 0,
      timer: undefined,
      disposed: false,
    };
    this.#entries.set(key, entry);
    this.#arm(entry);
    return entry.subscription;
  }

  #retain(entry: Entry): () => void {
    if (entry.disposed || this.#closed) {
      return NOOP;
    }
    entry.refs++;
    if (entry.timer !== undefined) {
      clearTimeout(entry.timer);
      entry.timer = undefined;
    }
    let released = false;
    return () => {
      if (released) {
        return;
      }
      released = true;
      this.#release(entry);
    };
  }

  #release(entry: Entry): void {
    if (entry.disposed) {
      return;
    }
    entry.refs = Math.max(0, entry.refs - 1);
    if (entry.refs > 0) {
      return;
    }
    if (this.#graceMs === 0) {
      this.#dispose(entry);
      return;
    }
    this.#arm(entry);
  }

  #arm(entry: Entry): void {
    if (entry.timer !== undefined) {
      clearTimeout(entry.timer);
    }
    const timer = setTimeout(() => {
      entry.timer = undefined;
      if (entry.refs === 0) {
        this.#dispose(entry);
      }
    }, this.#graceMs);
    unref(timer);
    entry.timer = timer;
  }

  #dispose(entry: Entry): void {
    if (entry.disposed) {
      return;
    }
    entry.disposed = true;
    entry.refs = 0;
    if (entry.timer !== undefined) {
      clearTimeout(entry.timer);
      entry.timer = undefined;
    }
    if (this.#entries.get(entry.key) === entry) {
      this.#entries.delete(entry.key);
    }
    entry.handle.close();
    this.#collect(entry.pool);
  }

  #pool(): Pool {
    let best: Pool | undefined;
    for (let index = this.#pools.length - 1; index >= 0; index--) {
      const pool = this.#pools[index] as Pool;
      if (pool.session.closed) {
        this.#pools.splice(index, 1);
        continue;
      }
      const size = pool.session.size;
      if (size < this.#capacity && (best === undefined || size > best.session.size)) {
        best = pool;
      }
    }
    if (best !== undefined) {
      return best;
    }
    const created: Pool = { session: this.#database.live(this.#sessionOptions), inflight: 0 };
    this.#pools.push(created);
    return created;
  }

  #collect(pool: Pool): void {
    const index = this.#pools.indexOf(pool);
    if (index < 0) {
      return;
    }
    if (pool.session.closed) {
      this.#pools.splice(index, 1);
      return;
    }
    if (pool.session.size === 0 && pool.inflight === 0) {
      this.#pools.splice(index, 1);
      pool.session.close();
    }
  }

  #route(collection: string, into: readonly object[] | undefined): Pool {
    this.#renew();
    if (this.#closed) {
      const session = this.#database.live({ ...this.#sessionOptions, autoResync: false });
      session.close();
      return { session, inflight: 0 };
    }
    if (into !== undefined) {
      for (const target of into) {
        const session = (target as Partial<AnyHandle>).session;
        if (session === undefined || session.closed) {
          continue;
        }
        const owned = this.#pools.find((pool) => pool.session === session);
        if (owned !== undefined) {
          return owned;
        }
      }
    }
    let best: Pool | undefined;
    let bestCount = 0;
    let counts: Map<Pool, number> | undefined;
    for (const entry of this.#entries.values()) {
      if (entry.collection !== collection || entry.disposed || entry.pool.session.closed) {
        continue;
      }
      counts ??= new Map();
      const count = (counts.get(entry.pool) ?? 0) + 1;
      counts.set(entry.pool, count);
      if (count > bestCount) {
        best = entry.pool;
        bestCount = count;
      }
    }
    if (best !== undefined) {
      return best;
    }
    for (const pool of this.#pools) {
      if (!pool.session.closed) {
        return pool;
      }
    }
    return this.#pool();
  }

  #track(pool: Pool, collection: string, mutation: LiveMutation<unknown>): void {
    const mirrored = new Set<Pool>();
    for (const entry of this.#entries.values()) {
      if (entry.collection === collection && entry.pool !== pool && !entry.disposed && !mirrored.has(entry.pool)) {
        mirrored.add(entry.pool);
        const layer = entry.pool.session.mutate;
        if (layer instanceof OptimisticLayer) {
          layer.mirror(mutation);
        }
      }
    }
    pool.inflight++;
    void mutation.written.then((result) => {
      if (result.ok) {
        this.invalidateCollection(collection);
      }
    });
    void mutation.settled.then(() => {
      pool.inflight = Math.max(0, pool.inflight - 1);
      if (!this.#closed) {
        this.#collect(pool);
      }
    });
  }
}

export function createLiveCache(database: LiveCacheDatabase, options?: LiveCacheOptions): LiveQueryCache {
  return new LiveQueryCache(database, options);
}
