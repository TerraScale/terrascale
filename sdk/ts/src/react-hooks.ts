'use client';
import { useCallback, useEffect, useMemo, useRef, useState, useSyncExternalStore } from 'react';
import type { CollectionHandle } from './collection.js';
import type { DatabaseClient } from './database.js';
import { resolveFilter, type FilterInput } from './filter.js';
import type { RequestOptions } from './http.js';
import {
  canonicalKey,
  type LiveAggregateOptions,
  type LiveAggregateRow,
  type LiveQueryCache,
  type LiveQueryOptions,
  type LiveReadable,
  type LiveRow,
  type LiveSnapshot,
  type LiveStatus,
  type LiveUpdateOptions,
} from './live/index.js';
import { toIncludeSpec, toSortSpecs, type IncludeInput } from './query.js';
import { missingDatabaseError, resolveLiveCache, useTerraScaleContext } from './react-provider.js';
import { createSdkError, fail, ok, type SdkError, type SdkResult } from './result.js';
import type { AnyCollectionDef, CollectionShape, ShapeOf, UntypedShape } from './schema.js';
import type { ReadonlySignal } from './signals.js';
import type { StoredDocument } from './types.js';

export type LiveHookTarget = string | { readonly name: string };

export type LiveRowData<TRow> = TRow extends { readonly data: infer D } ? D : Record<string, unknown>;

export type Equality<T> = (left: T, right: T) => boolean;

export interface UseLiveBaseOptions {
  readonly enabled?: boolean | undefined;
  readonly keepPreviousData?: boolean | undefined;
  readonly database?: DatabaseClient | undefined;
  readonly cache?: LiveQueryCache | undefined;
}

export interface UseLiveQueryOptions<TRow = LiveRow> extends UseLiveBaseOptions {
  readonly initialData?: readonly TRow[] | undefined;
}

export interface UseLiveQuerySelectOptions<TRow, TSelected> extends UseLiveQueryOptions<TRow> {
  readonly select: (snapshot: LiveSnapshot<LiveRowData<TRow>, string>) => TSelected;
  readonly equals?: Equality<TSelected> | undefined;
}

export interface UseLiveDocOptions<TShape extends CollectionShape = UntypedShape> extends UseLiveBaseOptions {
  readonly initialData?: LiveRow<TShape['data']> | null | undefined;
  readonly include?: readonly IncludeInput[] | undefined;
  readonly select?: readonly TShape['field'][] | undefined;
}

export interface UseLiveAggregateOptions extends UseLiveBaseOptions {
  readonly initialData?: readonly LiveAggregateRow[] | undefined;
}

export interface UseLiveSearchOptions<TShape extends CollectionShape = UntypedShape>
  extends UseLiveQueryOptions<LiveRow<TShape['data']>> {
  readonly debounceMs?: number | undefined;
  readonly minLength?: number | undefined;
  readonly where?: FilterInput<TShape['field'], TShape['relation']> | undefined;
  readonly limit?: number | undefined;
  readonly include?: readonly IncludeInput[] | undefined;
  readonly select?: readonly TShape['field'][] | undefined;
}

export interface UseLiveState {
  readonly status: LiveStatus;
  readonly error: SdkError | null;
  readonly isLoading: boolean;
  readonly isLive: boolean;
  readonly isPending: boolean;
  readonly isStale: boolean;
}

export interface UseLiveQueryResult<TRow = LiveRow, TAggKey extends string = string> extends UseLiveState {
  readonly items: readonly TRow[];
  readonly byId: ReadonlyMap<string, TRow>;
  readonly total: number | null;
  readonly isPlaceholderData: boolean;
  readonly snapshot: LiveSnapshot<LiveRowData<TRow>, TAggKey>;
  readonly resync: () => void;
}

export interface UseLiveSelectedResult<TSelected> extends UseLiveState {
  readonly data: TSelected;
  readonly isPlaceholderData: boolean;
  readonly resync: () => void;
}

export interface UseLiveDocResult<TShape extends CollectionShape = UntypedShape> extends UseLiveState {
  readonly data: LiveRow<TShape['data']> | null;
  readonly isPlaceholderData: boolean;
  readonly snapshot: LiveSnapshot<TShape['data'], string>;
  readonly update: (
    patch: TShape['update'],
    options?: LiveUpdateOptions,
  ) => Promise<SdkResult<StoredDocument<TShape['data']>>>;
  readonly remove: (options?: RequestOptions) => Promise<SdkResult<void>>;
  readonly resync: () => void;
}

export interface UseLiveAggregateResult extends UseLiveState {
  readonly rows: readonly LiveAggregateRow[];
  readonly isPlaceholderData: boolean;
  readonly snapshot: LiveSnapshot<never, string>;
  readonly resync: () => void;
}

export type AnySnapshot = LiveSnapshot<unknown, string>;

export interface AcquiredHandle extends LiveReadable<AnySnapshot> {
  readonly closed: boolean;
  readonly session: { reconnect(): void };
}

export interface Acquired {
  readonly handle: AcquiredHandle;
  retain(): () => void;
}

export type Acquire = (cache: LiveQueryCache, key: string) => Acquired;

type Placeholder = 'previous' | 'initial' | null;

interface SelectMemo<S, R> {
  readonly source: S;
  readonly select: (source: S) => R;
  readonly value: R;
}

export interface ImplQueryOptions extends UseLiveBaseOptions {
  readonly initialData?: readonly LiveRow<unknown>[] | undefined;
  readonly select?: ((snapshot: never) => unknown) | undefined;
  readonly equals?: ((left: never, right: never) => boolean) | undefined;
}

interface Display {
  readonly raw: AnySnapshot;
  readonly display: AnySnapshot;
  readonly active: boolean;
  readonly pending: boolean;
  readonly placeholder: Placeholder;
  readonly cache: LiveQueryCache | null;
  readonly resync: () => void;
}

type Compact<T> = { [K in keyof T]?: Exclude<T[K], undefined> };

const PROVISIONAL_RELEASE_MS = 5_000;

const EMPTY_ROWS: readonly never[] = Object.freeze([]);

const EMPTY_INDEX: ReadonlyMap<string, never> = new Map<string, never>();

function emptySnapshot(status: LiveStatus): AnySnapshot {
  return Object.freeze({
    items: EMPTY_ROWS,
    byId: EMPTY_INDEX,
    total: null,
    aggregateRows: null,
    status,
    error: null,
    at: null,
    pending: false,
  });
}

const CONNECTING_SNAPSHOT = emptySnapshot('connecting');

const IDLE_SNAPSHOT = emptySnapshot('closed');

function idleSnapshot(): AnySnapshot {
  return IDLE_SNAPSHOT;
}

function noopUnsubscribe(): void {}

function noopSubscribe(): () => void {
  return noopUnsubscribe;
}

function once(release: () => void): () => void {
  let done = false;
  return () => {
    if (!done) {
      done = true;
      release();
    }
  };
}

export function compact<T extends object>(value: T): Compact<T> {
  const result: Record<string, unknown> = {};
  for (const key of Object.keys(value)) {
    const entry = (value as Record<string, unknown>)[key];
    if (entry !== undefined) {
      result[key] = entry;
    }
  }
  return result as Compact<T>;
}

export function hookTargetName(target: LiveHookTarget): string {
  return typeof target === 'string' ? target : target.name;
}

function includeKey(include: readonly IncludeInput[] | undefined): unknown {
  return include === undefined || include.length === 0 ? undefined : include.map(toIncludeSpec);
}

function whereNode<F extends string, R extends string>(where: FilterInput<F, R> | undefined): ReturnType<typeof resolveFilter> | undefined {
  return where === undefined ? undefined : resolveFilter(where as FilterInput);
}

function invalid(message: string): SdkResult<never> {
  return fail(createSdkError('invalid', 'validation_error', message));
}

class SubscriptionStore {
  readonly #acquire: () => Acquired;
  #sub: Acquired | null = null;
  #provisional: (() => void) | null = null;
  #timer: ReturnType<typeof setTimeout> | undefined;

  constructor(acquire: () => Acquired) {
    this.#acquire = acquire;
  }

  readonly subscribe = (listener: () => void): (() => void) => {
    const sub = this.#ensure(true);
    const release = once(sub.retain());
    this.#dropProvisional();
    const unsubscribe = sub.handle.subscribe(listener);
    return () => {
      unsubscribe();
      release();
    };
  };

  readonly getSnapshot = (): AnySnapshot => this.#ensure(false).handle.get();

  readonly getServerSnapshot = (): AnySnapshot => CONNECTING_SNAPSHOT;

  reconnect(): void {
    const sub = this.#sub;
    if (sub !== null && !sub.handle.closed) {
      sub.handle.session.reconnect();
    }
  }

  #ensure(renew: boolean): Acquired {
    const current = this.#sub;
    if (current !== null && !(renew && current.handle.closed)) {
      return current;
    }
    this.#dropProvisional();
    const next = this.#acquire();
    this.#sub = next;
    if (!renew) {
      this.#provisional = once(next.retain());
      const timer = setTimeout(() => this.#dropProvisional(), PROVISIONAL_RELEASE_MS);
      (timer as { unref?: () => void }).unref?.();
      this.#timer = timer;
    }
    return next;
  }

  #dropProvisional(): void {
    if (this.#timer !== undefined) {
      clearTimeout(this.#timer);
      this.#timer = undefined;
    }
    const release = this.#provisional;
    this.#provisional = null;
    release?.();
  }
}

function overlay(raw: AnySnapshot, base: AnySnapshot): AnySnapshot {
  return {
    items: base.items,
    get byId() {
      return base.byId;
    },
    total: base.total,
    aggregateRows: base.aggregateRows,
    status: raw.status,
    error: raw.error,
    at: raw.at,
    pending: raw.pending,
  };
}

export function snapshotOf(items: readonly LiveRow<unknown>[], aggregateRows: readonly LiveAggregateRow[] | null): AnySnapshot {
  let index: ReadonlyMap<string, LiveRow<unknown>> | undefined;
  return {
    items,
    get byId() {
      if (index === undefined) {
        const map = new Map<string, LiveRow<unknown>>();
        for (const row of items) {
          map.set(row.id, row);
        }
        index = map;
      }
      return index;
    },
    total: null,
    aggregateRows,
    status: 'connecting',
    error: null,
    at: null,
    pending: false,
  };
}

function isWaiting(snapshot: AnySnapshot): boolean {
  return snapshot.at === null && (snapshot.status === 'connecting' || snapshot.status === 'reconnecting');
}

export function useLiveSource(
  hook: string,
  key: string | null,
  acquire: Acquire,
  options: UseLiveBaseOptions | undefined,
  initial: AnySnapshot | null,
  keepPreviousDefault: boolean,
  revision?: number,
): Display {
  const context = useTerraScaleContext();
  const cache = resolveLiveCache(context, options?.cache, options?.database);
  const active = key !== null && options?.enabled !== false;
  if (active && cache === null) {
    throw missingDatabaseError(hook);
  }
  const storeKey = active ? key : null;
  const store = useMemo(
    () => (storeKey === null || cache === null ? null : new SubscriptionStore(() => acquire(cache, storeKey))),
    [cache, storeKey],
  );
  const raw = useSyncExternalStore(
    store === null ? noopSubscribe : store.subscribe,
    store === null ? idleSnapshot : store.getSnapshot,
    store === null ? idleSnapshot : store.getServerSnapshot,
  );
  const previousRef = useMemo(() => ({ current: null as AnySnapshot | null }), [cache, revision]);
  useEffect(() => {
    if (raw.at !== null) {
      previousRef.current = raw;
    }
  }, [previousRef, raw]);
  const pending = active && isWaiting(raw);
  const keepPrevious = options?.keepPreviousData ?? keepPreviousDefault;
  const previous = pending && keepPrevious ? previousRef.current : null;
  const failedEmpty = active && raw.status === 'error' && raw.at === null;
  const placeholder: Placeholder = previous !== null ? 'previous' : (pending || !active || failedEmpty) && initial !== null ? 'initial' : null;
  const base = placeholder === 'previous' ? previous : placeholder === 'initial' ? initial : null;
  const display = useMemo(() => (base === null ? raw : overlay(raw, base)), [raw, base]);
  const resync = useCallback(() => store?.reconnect(), [store]);
  return { raw, display, active, pending, placeholder, cache, resync };
}

export function liveState(source: Display): UseLiveState {
  const { display, active, pending, placeholder } = source;
  const status = active ? display.status : 'closed';
  return {
    status,
    error: display.error,
    isLoading: pending && placeholder === null,
    isLive: status === 'live',
    isPending: pending,
    isStale: placeholder === 'previous' || (placeholder === 'initial' && status === 'error') || (display.at !== null && status !== 'live'),
  };
}

export function useSelected<S, R>(
  cache: LiveQueryCache | null,
  source: S,
  select: ((source: S) => R) | undefined,
  equals: Equality<R> | undefined,
  revision?: number,
): R | undefined {
  const memo = useMemo(() => ({ current: null as SelectMemo<S, R> | null }), [cache, revision]);
  if (select === undefined) {
    return undefined;
  }
  const previous = memo.current;
  if (previous !== null && previous.source === source && previous.select === select) {
    return previous.value;
  }
  const next = select(source);
  const value = previous !== null && (equals ?? Object.is)(previous.value, next) ? previous.value : next;
  memo.current = { source, select, value };
  return value;
}

function useSelectedStore<S, R>(
  subscribe: (listener: () => void) => () => void,
  read: () => S,
  select: ((source: S) => R) | undefined,
  equals: Equality<R> | undefined,
): S | R {
  const memo = useRef<SelectMemo<S, R> | null>(null);
  const selectRef = useRef(select);
  const equalsRef = useRef(equals);
  selectRef.current = select;
  equalsRef.current = equals;
  const getSnapshot = useCallback((): S | R => {
    const source = read();
    const pick = selectRef.current;
    if (pick === undefined) {
      return source;
    }
    const previous = memo.current;
    if (previous !== null && Object.is(previous.source, source) && previous.select === pick) {
      return previous.value;
    }
    const next = pick(source);
    const value = previous !== null && (equalsRef.current ?? Object.is)(previous.value, next) ? previous.value : next;
    memo.current = { source, select: pick, value };
    return value;
  }, [read]);
  return useSyncExternalStore(subscribe, getSnapshot, getSnapshot);
}

export function useLive<S>(handle: LiveReadable<S>): S;
export function useLive<S, R>(handle: LiveReadable<S>, select: (snapshot: S) => R, equals?: Equality<R>): R;
export function useLive<S, R>(handle: LiveReadable<S>, select?: (snapshot: S) => R, equals?: Equality<R>): S | R {
  const subscribe = useCallback((listener: () => void) => handle.subscribe(listener), [handle]);
  const read = useCallback(() => handle.get(), [handle]);
  return useSelectedStore(subscribe, read, select, equals);
}

export function useSignal<T>(source: ReadonlySignal<T>): T;
export function useSignal<T, R>(source: ReadonlySignal<T>, select: (value: T) => R, equals?: Equality<R>): R;
export function useSignal<T, R>(source: ReadonlySignal<T>, select?: (value: T) => R, equals?: Equality<R>): T | R {
  const subscribe = useCallback((listener: () => void) => source.subscribe(listener), [source]);
  const read = useCallback(() => source.peek(), [source]);
  return useSelectedStore(subscribe, read, select, equals);
}

type QueryInput<TShape extends CollectionShape> = LiveQueryOptions<TShape['field'], TShape['relation']>;

type DefRow<TDef extends AnyCollectionDef, TIncluded> = LiveRow<ShapeOf<TDef>['data'] & TIncluded>;

type ShapeRow<TShape extends CollectionShape, TIncluded> = LiveRow<TShape['data'] & TIncluded>;

export function useLiveQuery<TDef extends AnyCollectionDef, TSelected, TIncluded extends object = {}>(
  target: TDef,
  query: QueryInput<ShapeOf<TDef>> | undefined,
  options: UseLiveQuerySelectOptions<DefRow<TDef, TIncluded>, TSelected>,
): UseLiveSelectedResult<TSelected>;
export function useLiveQuery<TShape extends CollectionShape, TSelected, TIncluded extends object = {}>(
  target: CollectionHandle<TShape>,
  query: QueryInput<TShape> | undefined,
  options: UseLiveQuerySelectOptions<ShapeRow<TShape, TIncluded>, TSelected>,
): UseLiveSelectedResult<TSelected>;
export function useLiveQuery<TSelected, TData extends object = Record<string, unknown>, TIncluded extends object = {}>(
  target: string,
  query: LiveQueryOptions | undefined,
  options: UseLiveQuerySelectOptions<LiveRow<TData & TIncluded>, TSelected>,
): UseLiveSelectedResult<TSelected>;
export function useLiveQuery<TDef extends AnyCollectionDef, TIncluded extends object = {}>(
  target: TDef,
  query?: QueryInput<ShapeOf<TDef>>,
  options?: UseLiveQueryOptions<DefRow<TDef, TIncluded>>,
): UseLiveQueryResult<DefRow<TDef, TIncluded>>;
export function useLiveQuery<TShape extends CollectionShape, TIncluded extends object = {}>(
  target: CollectionHandle<TShape>,
  query?: QueryInput<TShape>,
  options?: UseLiveQueryOptions<ShapeRow<TShape, TIncluded>>,
): UseLiveQueryResult<ShapeRow<TShape, TIncluded>>;
export function useLiveQuery<TData extends object = Record<string, unknown>, TIncluded extends object = {}>(
  target: string,
  query?: LiveQueryOptions,
  options?: UseLiveQueryOptions<LiveRow<TData & TIncluded>>,
): UseLiveQueryResult<LiveRow<TData & TIncluded>>;
export function useLiveQuery(
  target: LiveHookTarget,
  query?: LiveQueryOptions,
  options?: ImplQueryOptions,
): UseLiveQueryResult<LiveRow<unknown>> | UseLiveSelectedResult<unknown> {
  const name = hookTargetName(target);
  const where = whereNode(query?.where);
  const input: LiveQueryOptions = compact({
    where,
    sort: query?.sort,
    include: query?.include,
    select: query?.select,
    limit: query?.limit,
    total: query?.total,
  });
  const key = canonicalKey(
    'query',
    name,
    compact({
      where,
      sort: toSortSpecs(query?.sort),
      include: includeKey(query?.include),
      select: query?.select,
      limit: query?.limit,
      total: query?.total === true ? true : undefined,
    }),
  );
  const initialData = options?.initialData;
  const initial = useMemo(() => (initialData === undefined ? null : snapshotOf(initialData, null)), [initialData]);
  const acquire: Acquire = (cache, cacheKey) => cache.acquireQuery(name, input, cacheKey);
  const source = useLiveSource('useLiveQuery()', key, acquire, options, initial, false);
  const select = options?.select as ((snapshot: AnySnapshot) => unknown) | undefined;
  const equals = options?.equals as Equality<unknown> | undefined;
  const selected = useSelected(source.cache, source.display, select, equals);
  return useMemo(() => {
    const state = liveState(source);
    const { display, placeholder, resync } = source;
    if (select !== undefined) {
      return { ...state, data: selected, isPlaceholderData: placeholder !== null, resync };
    }
    return queryResult(state, display, placeholder, resync);
  }, [source.display, source.active, source.pending, source.placeholder, source.resync, select !== undefined, selected]);
}

export function queryResult<TKind extends string>(
  state: UseLiveState,
  display: AnySnapshot,
  placeholder: Placeholder,
  resync: () => void,
): UseLiveQueryResult<LiveRow<unknown>, TKind> {
  return {
    ...state,
    items: display.items,
    get byId() {
      return display.byId;
    },
    total: display.total,
    isPlaceholderData: placeholder !== null,
    snapshot: display as LiveSnapshot<unknown, TKind>,
    resync,
  };
}

export function useLiveDoc<TDef extends AnyCollectionDef>(
  target: TDef,
  id: string | null | undefined,
  options?: UseLiveDocOptions<ShapeOf<TDef>>,
): UseLiveDocResult<ShapeOf<TDef>>;
export function useLiveDoc<TShape extends CollectionShape>(
  target: CollectionHandle<TShape>,
  id: string | null | undefined,
  options?: UseLiveDocOptions<TShape>,
): UseLiveDocResult<TShape>;
export function useLiveDoc<TData extends object = Record<string, unknown>>(
  target: string,
  id: string | null | undefined,
  options?: UseLiveDocOptions<UntypedShape<TData>>,
): UseLiveDocResult<UntypedShape<TData>>;
export function useLiveDoc(
  target: LiveHookTarget,
  id: string | null | undefined,
  options?: UseLiveDocOptions,
): UseLiveDocResult {
  const name = hookTargetName(target);
  const docId = id ?? '';
  const input = compact({ include: options?.include, select: options?.select });
  const key = docId === '' ? null : canonicalKey('doc', name, compact({ id: docId, include: includeKey(input.include), select: input.select }));
  const initialData = options?.initialData;
  const initial = useMemo(
    () => (initialData === undefined ? null : snapshotOf(initialData === null ? EMPTY_ROWS : [initialData], null)),
    [initialData],
  );
  const acquire: Acquire = (cache, cacheKey) => cache.acquireDoc(name, docId, input, cacheKey);
  const source = useLiveSource('useLiveDoc()', key, acquire, options, initial, false);
  const cache = source.cache;
  const update = useCallback(
    (patch: Record<string, unknown>, updateOptions?: LiveUpdateOptions): Promise<SdkResult<StoredDocument<Record<string, unknown>>>> => {
      if (docId === '') {
        return Promise.resolve(invalid('useLiveDoc().update() needs a non-empty document id.'));
      }
      if (cache === null) {
        return Promise.resolve(invalid('useLiveDoc().update() needs a TerraScale live cache.'));
      }
      return cache.mutate.update<Record<string, unknown>>(name, docId, patch, updateOptions).written;
    },
    [cache, name, docId],
  );
  const remove = useCallback(
    async (removeOptions?: RequestOptions): Promise<SdkResult<void>> => {
      if (docId === '') {
        return invalid('useLiveDoc().remove() needs a non-empty document id.');
      }
      if (cache === null) {
        return invalid('useLiveDoc().remove() needs a TerraScale live cache.');
      }
      const result = await cache.mutate.delete(name, docId, removeOptions).written;
      return result.ok ? ok(undefined) : result;
    },
    [cache, name, docId],
  );
  return useMemo(() => {
    const { display, placeholder, resync } = source;
    return {
      ...liveState(source),
      data: display.items[0] ?? null,
      isPlaceholderData: placeholder !== null,
      snapshot: display as LiveSnapshot<Record<string, unknown>, string>,
      update,
      remove,
      resync,
    };
  }, [source.display, source.active, source.pending, source.placeholder, source.resync, update, remove]) as UseLiveDocResult;
}

export function useLiveAggregate<TDef extends AnyCollectionDef, const TGroup extends string = string, const TAs extends string = string>(
  target: TDef,
  aggregate: LiveAggregateOptions<ShapeOf<TDef>['field'], TGroup, TAs>,
  options?: UseLiveAggregateOptions,
): UseLiveAggregateResult;
export function useLiveAggregate<TShape extends CollectionShape, const TGroup extends string = string, const TAs extends string = string>(
  target: CollectionHandle<TShape>,
  aggregate: LiveAggregateOptions<TShape['field'], TGroup, TAs>,
  options?: UseLiveAggregateOptions,
): UseLiveAggregateResult;
export function useLiveAggregate<const TGroup extends string = string, const TAs extends string = string>(
  target: string,
  aggregate: LiveAggregateOptions<string, TGroup, TAs>,
  options?: UseLiveAggregateOptions,
): UseLiveAggregateResult;
export function useLiveAggregate(
  target: LiveHookTarget,
  aggregate: LiveAggregateOptions,
  options?: UseLiveAggregateOptions,
): UseLiveAggregateResult {
  const name = hookTargetName(target);
  const where = whereNode(aggregate.where);
  const input: LiveAggregateOptions = compact({ where, groupBy: aggregate.groupBy, metrics: aggregate.metrics });
  const key = canonicalKey('aggregate', name, input);
  const initialData = options?.initialData;
  const initial = useMemo(() => (initialData === undefined ? null : snapshotOf(EMPTY_ROWS, initialData)), [initialData]);
  const acquire: Acquire = (cache, cacheKey) => cache.acquireAggregate(name, input, cacheKey);
  const source = useLiveSource('useLiveAggregate()', key, acquire, options, initial, false);
  return useMemo(() => {
    const { display, placeholder, resync } = source;
    return {
      ...liveState(source),
      rows: display.aggregateRows ?? EMPTY_ROWS,
      isPlaceholderData: placeholder !== null,
      snapshot: display as LiveSnapshot<never, string>,
      resync,
    };
  }, [source.display, source.active, source.pending, source.placeholder, source.resync]);
}

function useDebounced(value: string, delayMs: number): string {
  const [debounced, setDebounced] = useState(value);
  useEffect(() => {
    if (debounced === value) {
      return undefined;
    }
    if (delayMs <= 0) {
      setDebounced(value);
      return undefined;
    }
    const timer = setTimeout(() => setDebounced(value), delayMs);
    return () => clearTimeout(timer);
  }, [value, delayMs, debounced]);
  return delayMs <= 0 ? value : debounced;
}

function nonNegativeOr(value: number | undefined, fallback: number): number {
  return value !== undefined && Number.isFinite(value) && value >= 0 ? value : fallback;
}

export function useLiveSearch<TDef extends AnyCollectionDef>(
  target: TDef,
  queryText: string,
  options?: UseLiveSearchOptions<ShapeOf<TDef>>,
): UseLiveQueryResult<LiveRow<ShapeOf<TDef>['data']>>;
export function useLiveSearch<TShape extends CollectionShape>(
  target: CollectionHandle<TShape>,
  queryText: string,
  options?: UseLiveSearchOptions<TShape>,
): UseLiveQueryResult<LiveRow<TShape['data']>>;
export function useLiveSearch<TData extends object = Record<string, unknown>>(
  target: string,
  queryText: string,
  options?: UseLiveSearchOptions<UntypedShape<TData>>,
): UseLiveQueryResult<LiveRow<TData>>;
export function useLiveSearch(
  target: LiveHookTarget,
  queryText: string,
  options?: UseLiveSearchOptions,
): UseLiveQueryResult<LiveRow<unknown>> {
  const name = hookTargetName(target);
  const debounced = useDebounced(queryText, nonNegativeOr(options?.debounceMs, 150));
  const text = debounced.trim();
  const where = whereNode(options?.where);
  const input = compact({ where, limit: options?.limit, include: options?.include, select: options?.select });
  const searchable = text !== '' && text.length >= Math.max(nonNegativeOr(options?.minLength, 1), 1);
  const key = searchable
    ? canonicalKey('search', name, compact({ query: text, where, limit: input.limit, include: includeKey(input.include), select: input.select }))
    : null;
  const initialData = options?.initialData;
  const initial = useMemo(() => (initialData === undefined ? null : snapshotOf(initialData, null)), [initialData]);
  const acquire: Acquire = (cache, cacheKey) => cache.acquireSearch(name, text, input, cacheKey);
  const source = useLiveSource('useLiveSearch()', key, acquire, options, initial, true);
  return useMemo(
    () => queryResult(liveState(source), source.display, source.placeholder, source.resync),
    [source.display, source.active, source.pending, source.placeholder, source.resync],
  );
}
