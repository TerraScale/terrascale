'use client';
import { useMemo } from 'react';
import type { LiveQueryCache, LiveRow } from './live/index.js';
import { ownsWatch, watchCacheError, watchSourceOf } from './live/identity.js';
import type { QueryBuilder, QueryWatchSource } from './query.js';
import {
  liveState,
  queryResult,
  snapshotOf,
  useLiveSource,
  useSelected,
  type Acquire,
  type AnySnapshot,
  type Equality,
  type ImplQueryOptions,
  type UseLiveBaseOptions,
  type UseLiveQueryOptions,
  type UseLiveQueryResult,
  type UseLiveQuerySelectOptions,
  type UseLiveSelectedResult,
} from './react-hooks.js';
import { useTerraScaleContext, type TerraScaleContextValue } from './react-provider.js';
import type { CollectionShape } from './schema.js';

export type WatchRow<TBuilder> = TBuilder extends QueryBuilder<infer TShape, infer TIncluded> ? LiveRow<TShape['data'] & TIncluded> : never;

export type UseWatchOptions<TRow> = Omit<UseLiveQueryOptions<TRow>, 'database'>;

export type UseWatchSelectOptions<TRow, TSelected> = Omit<UseLiveQuerySelectOptions<TRow, TSelected>, 'database'>;

type AnyBuilder = QueryBuilder<CollectionShape, object>;

function watchSource(builder: AnyBuilder | null | undefined): QueryWatchSource | null {
  if (builder === null || builder === undefined) {
    return null;
  }
  const source = builder[watchSourceOf];
  if (source === undefined) {
    throw new Error('useWatch() needs a query builder created by collection.query().');
  }
  return source;
}

function watchCache(
  context: TerraScaleContextValue,
  cache: LiveQueryCache | undefined,
  source: QueryWatchSource | null,
): LiveQueryCache | undefined {
  if (source === null) {
    return cache;
  }
  if (cache !== undefined) {
    if (!cache[ownsWatch](source)) {
      throw watchCacheError(source.collection);
    }
    return cache;
  }
  const own = context.cache;
  return own !== null && !own.isClosed && own[ownsWatch](source) ? own : source.sharedCache();
}

export function useWatch<TShape extends CollectionShape, TIncluded extends object, TSelected>(
  builder: QueryBuilder<TShape, TIncluded> | null | undefined,
  options: UseWatchSelectOptions<LiveRow<TShape['data'] & TIncluded>, TSelected>,
): UseLiveSelectedResult<TSelected>;
export function useWatch<TShape extends CollectionShape, TIncluded extends object>(
  builder: QueryBuilder<TShape, TIncluded> | null | undefined,
  options?: UseWatchOptions<LiveRow<TShape['data'] & TIncluded>>,
): UseLiveQueryResult<LiveRow<TShape['data'] & TIncluded>>;
export function useWatch(
  builder: AnyBuilder | null | undefined,
  options?: ImplQueryOptions,
): UseLiveQueryResult<LiveRow<unknown>> | UseLiveSelectedResult<unknown> {
  const source = watchSource(builder);
  const context = useTerraScaleContext();
  const cache = watchCache(context, options?.cache, source);
  const key = source === null || builder === null || builder === undefined ? null : source.key(builder);
  const acquire: Acquire = (target, cacheKey) => target.acquireWatch(builder as AnyBuilder, cacheKey);
  const base: UseLiveBaseOptions = {
    enabled: options?.enabled,
    keepPreviousData: options?.keepPreviousData,
    cache,
  };
  const initialData = options?.initialData;
  const initial = useMemo(() => (initialData === undefined ? null : snapshotOf(initialData, null)), [initialData]);
  const revision = source?.identity.revision();
  const live = useLiveSource('useWatch()', key, acquire, base, initial, false, revision);
  const select = options?.select as ((snapshot: AnySnapshot) => unknown) | undefined;
  const equals = options?.equals as Equality<unknown> | undefined;
  const selected = useSelected(live.cache, live.display, select, equals, revision);
  return useMemo(() => {
    const state = liveState(live);
    if (select !== undefined) {
      return { ...state, data: selected, isPlaceholderData: live.placeholder !== null, resync: live.resync };
    }
    return queryResult(state, live.display, live.placeholder, live.resync);
  }, [live.display, live.active, live.pending, live.placeholder, live.resync, select !== undefined, selected]);
}
