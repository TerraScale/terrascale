'use client';
import { useCallback, useMemo, useRef, useState } from 'react';
import type { LiveQueryCache, LiveRow, LiveStatus } from './live/index.js';
import { watchSourceOf } from './live/identity.js';
import { sameRecord } from './live/store.js';
import type { QueryBuilder } from './query.js';
import type { SdkError } from './result.js';
import type { CollectionShape } from './schema.js';
import { useWatch } from './react-watch.js';

export const LIVE_PAGINATION_MAX_ITEMS = 500;

export type PaginationStatus = 'LoadingFirstPage' | 'LoadingMore' | 'CanLoadMore' | 'Exhausted';

export interface UsePaginatedQueryOptions {
  readonly initialNumItems: number;
  readonly enabled?: boolean | undefined;
  readonly cache?: LiveQueryCache | undefined;
}

export interface UsePaginatedQueryResult<TRow> {
  readonly results: readonly TRow[];
  readonly status: PaginationStatus;
  readonly isLoading: boolean;
  readonly loadMore: (numItems: number) => boolean;
  readonly total: number | null;
  readonly numItems: number;
  readonly maxItems: number;
  readonly atLimit: boolean;
  readonly error: SdkError | null;
  readonly connection: LiveStatus;
  readonly isLive: boolean;
  readonly isStale: boolean;
  readonly resync: () => void;
}

type AnyBuilder = QueryBuilder<CollectionShape, object>;

type AnyRow = LiveRow<unknown>;

interface PageWindow {
  readonly token: string | null;
  readonly count: number;
}

interface Settled {
  token: string | null;
  raw: readonly AnyRow[] | null;
  rows: readonly AnyRow[];
  byId: Map<string, AnyRow>;
}

const EMPTY: readonly AnyRow[] = Object.freeze([]);

const scopeIds = new WeakMap<object, number>();

let nextScopeId = 1;

function scopeId(scope: object): number {
  let id = scopeIds.get(scope);
  if (id === undefined) {
    id = nextScopeId++;
    scopeIds.set(scope, id);
  }
  return id;
}

function countOf(value: number, name: string): number {
  if (typeof value !== 'number' || !Number.isFinite(value) || value < 1) {
    throw new Error(`usePaginatedQuery() needs ${name} to be a positive number.`);
  }
  return Math.floor(value);
}

function sameRow(left: AnyRow, right: AnyRow): boolean {
  return (
    left.id === right.id &&
    left.updatedAt === right.updatedAt &&
    left.createdAt === right.createdAt &&
    left.pending === right.pending &&
    sameRecord(left.data, right.data)
  );
}

function stabilize(settled: Settled, raw: readonly AnyRow[]): void {
  if (settled.raw === raw) {
    return;
  }
  const previous = settled.byId;
  const byId = new Map<string, AnyRow>();
  const rows: AnyRow[] = new Array<AnyRow>(raw.length);
  const old = settled.rows;
  let reused = raw.length === old.length;
  for (let index = 0; index < raw.length; index++) {
    const next = raw[index] as AnyRow;
    const prior = previous.get(next.id);
    const row = prior !== undefined && (prior === next || sameRow(prior, next)) ? prior : next;
    rows[index] = row;
    byId.set(row.id, row);
    if (reused && old[index] !== row) {
      reused = false;
    }
  }
  settled.raw = raw;
  if (!reused) {
    settled.rows = rows;
    settled.byId = byId;
  }
}

export function usePaginatedQuery<TShape extends CollectionShape, TIncluded extends object>(
  builder: QueryBuilder<TShape, TIncluded> | null | undefined,
  options: UsePaginatedQueryOptions,
): UsePaginatedQueryResult<LiveRow<TShape['data'] & TIncluded>>;
export function usePaginatedQuery(
  input: AnyBuilder | null | undefined,
  options: UsePaginatedQueryOptions,
): UsePaginatedQueryResult<AnyRow> {
  const builder = input ?? null;
  const initial = countOf(options.initialNumItems, 'initialNumItems');
  const source = builder === null ? undefined : builder[watchSourceOf];
  if (builder !== null && source === undefined) {
    throw new Error('usePaginatedQuery() needs a query builder created by collection.query().');
  }
  const requestedLimit = builder === null ? undefined : builder.toRequest().limit;
  const maxItems = Math.min(
    requestedLimit === undefined ? LIVE_PAGINATION_MAX_ITEMS : countOf(requestedLimit, 'the query limit'),
    LIVE_PAGINATION_MAX_ITEMS,
  );
  const token =
    builder === null || source === undefined
      ? null
      : JSON.stringify([
          scopeId(source.identity.scope),
          source.identity.key,
          source.key(builder.limit(1).includeTotal(true)),
          requestedLimit ?? null,
          initial,
        ]);
  const [pageWindow, setPageWindow] = useState<PageWindow>(() => ({ token, count: initial }));
  if (pageWindow.token !== token) {
    setPageWindow({ token, count: initial });
  }
  const requested = pageWindow.token === token ? pageWindow.count : initial;
  const count = Math.min(requested, maxItems);
  const windowBuilder = useMemo(
    () => (builder === null ? null : builder.limit(count).includeTotal(true)),
    [token, count],
  );
  const live = useWatch(windowBuilder, {
    keepPreviousData: false,
    ...(options.enabled === undefined ? {} : { enabled: options.enabled }),
    ...(options.cache === undefined ? {} : { cache: options.cache }),
  });
  const settled = useMemo<Settled>(() => ({ token, raw: null, rows: EMPTY, byId: new Map() }), [token]);
  const active = token !== null && options.enabled !== false;
  const hasData = active && live.snapshot.at !== null;
  if (hasData) {
    stabilize(settled, live.items as readonly AnyRow[]);
  }
  const loaded = hasData || settled.raw !== null;
  const results = active && loaded ? settled.rows : EMPTY;
  const total = hasData ? live.total : null;
  const size = results.length;
  const more = total !== null ? size < total : size >= count;
  const atLimit = hasData && more && count >= maxItems;
  const status: PaginationStatus = !active || !loaded
    ? 'LoadingFirstPage'
    : !hasData
      ? 'LoadingMore'
      : more && count < maxItems
        ? 'CanLoadMore'
        : 'Exhausted';
  const gate = useRef({ token, status, count, maxItems });
  gate.current = { token, status, count, maxItems };
  const loadMore = useCallback((numItems: number): boolean => {
    const current = gate.current;
    if (current.status !== 'CanLoadMore' || typeof numItems !== 'number' || !Number.isFinite(numItems) || numItems < 1) {
      return false;
    }
    const next = Math.min(current.count + Math.floor(numItems), current.maxItems);
    if (next <= current.count) {
      return false;
    }
    current.status = 'LoadingMore';
    setPageWindow({ token: current.token, count: next });
    return true;
  }, []);
  const connection = active ? live.status : 'closed';
  const error = active ? live.error : null;
  const resync = live.resync;
  return useMemo(
    () => ({
      results: results as readonly AnyRow[],
      status,
      isLoading: active && error === null && (status === 'LoadingFirstPage' || status === 'LoadingMore'),
      loadMore,
      total,
      numItems: count,
      maxItems,
      atLimit,
      error,
      connection,
      isLive: connection === 'live',
      isStale: hasData ? live.isStale : status === 'LoadingMore',
      resync,
    }),
    [active, results, status, loadMore, total, count, maxItems, atLimit, error, connection, hasData, live.isStale, resync],
  );
}
