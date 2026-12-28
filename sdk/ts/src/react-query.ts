'use client';
import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { CollectionHandle, sessionRevision, type UpdateDocumentOptions, type WriteConditionOptions } from './collection.js';
import { DatabaseClient } from './database.js';
import { resolveFilter, type FilterInput } from './filter.js';
import { cacheDatabase } from './live/cache.js';
import { canonicalKey, type LiveInsertOptions, type LiveQueryCache } from './live/index.js';
import { repeatedCursorError } from './pagination.js';
import { toIncludeSpec, toSortSpecs, type IncludeInput, type SortInput } from './query.js';
import { compact, hookTargetName, type LiveHookTarget } from './react-hooks.js';
import { missingDatabaseError, resolveLiveCache, useTerraScaleContext } from './react-provider.js';
import { reportCallbackError } from './report.js';
import { createSdkError, fail, type SdkError, type SdkResult } from './result.js';
import { isCollectionDef, type AnyCollectionDef, type CollectionShape, type ShapeOf, type UntypedShape } from './schema.js';
import type { DeletedResponse, QueryRequest, StoredDocument } from './types.js';

export interface UseMutationOptions {
  readonly database?: DatabaseClient | undefined;
  readonly cache?: LiveQueryCache | undefined;
  readonly optimistic?: boolean | undefined;
  readonly onSuccess?: (() => void) | undefined;
  readonly onError?: ((error: SdkError) => void) | undefined;
  readonly onSettled?: (() => void) | undefined;
}

export interface UseMutationResult<TShape extends CollectionShape = UntypedShape> {
  readonly insert: (data: TShape['insert'], options?: LiveInsertOptions) => Promise<SdkResult<StoredDocument<TShape['data']>>>;
  readonly update: (
    id: string,
    patch: TShape['update'],
    options?: UpdateDocumentOptions<TShape['field']>,
  ) => Promise<SdkResult<StoredDocument<TShape['data']>>>;
  readonly upsert: (
    id: string,
    data: TShape['insert'],
    options?: WriteConditionOptions,
  ) => Promise<SdkResult<StoredDocument<TShape['data']>>>;
  readonly remove: (id: string, options?: WriteConditionOptions) => Promise<SdkResult<DeletedResponse>>;
  readonly isPending: boolean;
  readonly pendingCount: number;
  readonly error: SdkError | null;
  readonly reset: () => void;
}

export interface UseQueryInput<TShape extends CollectionShape = UntypedShape> {
  readonly where?: FilterInput<TShape['field'], TShape['relation']> | undefined;
  readonly sort?: SortInput | readonly SortInput[] | undefined;
  readonly include?: readonly IncludeInput[] | undefined;
  readonly select?: readonly TShape['field'][] | undefined;
  readonly limit?: number | undefined;
  readonly offset?: number | undefined;
  readonly total?: boolean | undefined;
  readonly cursor?: string | null | undefined;
}

export type UseQueryInitialData<TData> =
  | readonly StoredDocument<TData>[]
  | {
    readonly items: readonly StoredDocument<TData>[];
    readonly total?: number | null | undefined;
    readonly nextCursor?: string | null | undefined;
  };

export interface UseQueryOptions<TData = Record<string, unknown>> {
  readonly initialData?: UseQueryInitialData<TData> | undefined;
  readonly enabled?: boolean | undefined;
  readonly keepPreviousData?: boolean | undefined;
  readonly refetchOnFocus?: boolean | undefined;
  readonly refetchOnReconnect?: boolean | undefined;
  readonly database?: DatabaseClient | undefined;
  readonly cache?: LiveQueryCache | undefined;
}

export interface UseQueryResult<TData = Record<string, unknown>> {
  readonly items: readonly StoredDocument<TData>[];
  readonly total: number | null;
  readonly hasNextPage: boolean;
  readonly nextCursor: string | null;
  readonly isLoading: boolean;
  readonly isFetching: boolean;
  readonly isFetchingNextPage: boolean;
  readonly error: SdkError | null;
  readonly refetch: () => Promise<void>;
  readonly fetchNextPage: () => Promise<void>;
}

type UntypedHandle = CollectionHandle<UntypedShape>;

type Row = StoredDocument<unknown>;

interface MutationState {
  readonly pendingCount: number;
  readonly error: SdkError | null;
}

interface QueryIdentity {
  readonly key: string;
  readonly scope: string | null;
}

interface QueryState extends QueryIdentity {
  readonly items: readonly Row[] | null;
  readonly total: number | null;
  readonly nextCursor: string | null;
  readonly error: SdkError | null;
  readonly fetching: boolean;
  readonly fetchingNext: boolean;
  readonly origin: 'initial' | 'fetch';
}

interface QueryInputs extends QueryIdentity {
  readonly handle: UntypedHandle | null;
  readonly request: QueryRequest;
  readonly keepPrevious: boolean;
}

const EMPTY_ITEMS: readonly never[] = Object.freeze([]);

const IDLE_MUTATION: MutationState = Object.freeze({ pendingCount: 0, error: null });

interface CursorMark {
  readonly key: string;
  readonly cursor: string | null;
  readonly seen: ReadonlySet<string>;
}

const NO_CURSORS: ReadonlySet<string> = new Set<string>();

function noDatabase<T>(): Promise<SdkResult<T>> {
  return Promise.resolve(
    fail(
      createSdkError(
        'invalid',
        'validation_error',
        'useMutation() needs a database for confirmed writes; pass options.database or configure TerraScaleProvider with a database.',
      ),
    ),
  );
}

function useMounted(): { readonly current: boolean } {
  const mounted = useRef(false);
  useEffect(() => {
    mounted.current = true;
    return () => {
      mounted.current = false;
    };
  }, []);
  return mounted;
}

function handleFor(target: LiveHookTarget, database: DatabaseClient | null): UntypedHandle | null {
  if (target instanceof CollectionHandle) {
    return target as UntypedHandle;
  }
  if (database === null) {
    return null;
  }
  if (typeof target !== 'string' && isCollectionDef(target)) {
    return database.collection(target) as unknown as UntypedHandle;
  }
  return database.collection(hookTargetName(target));
}

function cacheClient(cache: LiveQueryCache | null): DatabaseClient | null {
  const owner = cache?.[cacheDatabase];
  return owner instanceof DatabaseClient ? owner : null;
}

export function useMutation<TDef extends AnyCollectionDef>(target: TDef, options?: UseMutationOptions): UseMutationResult<ShapeOf<TDef>>;
export function useMutation<TShape extends CollectionShape>(
  target: CollectionHandle<TShape>,
  options?: UseMutationOptions,
): UseMutationResult<TShape>;
export function useMutation<TData extends object = Record<string, unknown>>(
  target: string,
  options?: UseMutationOptions,
): UseMutationResult<UntypedShape<TData>>;
export function useMutation(target: LiveHookTarget, options?: UseMutationOptions): UseMutationResult {
  const context = useTerraScaleContext();
  const database = options?.database ?? context.database;
  const cache = resolveLiveCache(context, options?.cache, options?.database);
  const name = hookTargetName(target);
  const writer = database ?? cacheClient(cache);
  const handle = useMemo(() => handleFor(target, writer), [target, writer]);
  if (handle === null && cache === null) {
    throw missingDatabaseError('useMutation()');
  }
  const handleRef = useRef(handle);
  handleRef.current = handle;
  const callbacksRef = useRef({
    onSuccess: options?.onSuccess,
    onError: options?.onError,
    onSettled: options?.onSettled,
  });
  callbacksRef.current = {
    onSuccess: options?.onSuccess,
    onError: options?.onError,
    onSettled: options?.onSettled,
  };
  const viaSession = handle === null && cache !== null;
  const mounted = useMounted();
  const [state, setState] = useState<MutationState>(IDLE_MUTATION);
  const track = useCallback(
    async <T>(run: () => Promise<SdkResult<T>>): Promise<SdkResult<T>> => {
      if (mounted.current) {
        setState((current) => ({ pendingCount: current.pendingCount + 1, error: current.error }));
      }
      let result: SdkResult<T> | undefined;
      try {
        result = await run();
        return result;
      } finally {
        if (mounted.current) {
          const failure = result !== undefined && !result.ok ? result.error : null;
          setState((current) => ({
            pendingCount: Math.max(current.pendingCount - 1, 0),
            error: failure ?? (result === undefined ? current.error : null),
          }));
          if (result !== undefined) {
            try {
              if (result.ok) {
                callbacksRef.current.onSuccess?.();
              } else {
                callbacksRef.current.onError?.(result.error);
              }
            } catch (cause) {
              reportCallbackError(cause);
            }
            try {
              callbacksRef.current.onSettled?.();
            } catch (cause) {
              reportCallbackError(cause);
            }
          }
        }
      }
    },
    [mounted],
  );
  const direct = useCallback(
    async <T>(write: Promise<SdkResult<T>>): Promise<SdkResult<T>> => {
      const result = await write;
      if (result.ok) {
        cache?.invalidateCollection(name);
      }
      return result;
    },
    [cache, name],
  );
  const insert = useCallback(
    (data: Record<string, unknown>, insertOptions?: LiveInsertOptions) =>
      track(() => {
        if (viaSession && cache !== null) {
          return cache.mutate.insert<Record<string, unknown>>(name, data, insertOptions).written;
        }
        const current = handleRef.current;
        if (current === null) {
          return noDatabase<StoredDocument<unknown>>();
        }
        const body = insertOptions?.id === undefined ? data : { ...data, id: insertOptions.id };
        return direct(current.insert(body, insertOptions));
      }),
    [track, direct, viaSession, cache, name],
  );
  const update = useCallback(
    (id: string, patch: Record<string, unknown>, updateOptions?: UpdateDocumentOptions) =>
      track(() => {
        if (viaSession && cache !== null && updateOptions?.expectedUpdatedAt === undefined) {
          return cache.mutate.update<Record<string, unknown>>(name, id, patch, updateOptions).written;
        }
        const current = handleRef.current;
        return current === null ? noDatabase<StoredDocument<unknown>>() : direct(current.update(id, patch, updateOptions));
      }),
    [track, direct, viaSession, cache, name],
  );
  const upsert = useCallback(
    (id: string, data: Record<string, unknown>, upsertOptions?: WriteConditionOptions) =>
      track(() => {
        const current = handleRef.current;
        return current === null ? noDatabase<StoredDocument<unknown>>() : direct(current.upsert(id, data, upsertOptions));
      }),
    [track, direct],
  );
  const remove = useCallback(
    (id: string, removeOptions?: WriteConditionOptions) =>
      track(() => {
        if (viaSession && cache !== null && removeOptions?.expectedUpdatedAt === undefined) {
          return cache.mutate.delete(name, id, removeOptions).written;
        }
        const current = handleRef.current;
        return current === null ? noDatabase<DeletedResponse>() : direct(current.delete(id, removeOptions));
      }),
    [track, direct, viaSession, cache, name],
  );
  const reset = useCallback(() => {
    setState((current) => (current.error === null ? current : { pendingCount: current.pendingCount, error: null }));
  }, []);
  return useMemo(
    () => ({
      insert,
      update,
      upsert,
      remove,
      isPending: state.pendingCount > 0,
      pendingCount: state.pendingCount,
      error: state.error,
      reset,
    }),
    [insert, update, upsert, remove, state, reset],
  ) as UseMutationResult;
}

function toRequest(query: UseQueryInput | undefined): QueryRequest {
  const sort = toSortSpecs(query?.sort);
  const include = query?.include;
  const cursor = query?.cursor;
  return compact({
    where: query?.where === undefined ? undefined : resolveFilter(query.where as FilterInput),
    sort: sort === undefined || sort.length === 0 ? undefined : sort,
    include: include === undefined || include.length === 0 ? undefined : include.map(toIncludeSpec),
    select: query?.select === undefined || query.select.length === 0 ? undefined : [...query.select],
    limit: query?.limit,
    offset: query?.offset,
    cursor: cursor === null || cursor === '' ? undefined : cursor,
    includeTotal: query?.total === true,
  });
}

function fromInitial({ key, scope }: QueryIdentity, initial: UseQueryInitialData<unknown> | undefined, fetching: boolean): QueryState {
  if (initial === undefined) {
    return { key, scope, items: null, total: null, nextCursor: null, error: null, fetching, fetchingNext: false, origin: 'fetch' };
  }
  const page = Array.isArray(initial)
    ? { items: initial as readonly Row[], total: null, nextCursor: null }
    : (initial as { readonly items: readonly Row[]; readonly total?: number | null; readonly nextCursor?: string | null });
  return {
    key,
    scope,
    items: page.items,
    total: page.total ?? null,
    nextCursor: page.nextCursor === undefined || page.nextCursor === '' ? null : page.nextCursor,
    error: null,
    fetching: false,
    fetchingNext: false,
    origin: 'initial',
  };
}

function rekey(state: QueryState, { key, scope, keepPrevious }: QueryInputs, fetching: boolean): QueryState {
  if (state.key === key) {
    return state;
  }
  const keep = keepPrevious && state.scope === scope;
  return {
    key,
    scope,
    items: keep ? state.items : null,
    total: keep ? state.total : null,
    nextCursor: null,
    error: null,
    fetching,
    fetchingNext: false,
    origin: 'fetch',
  };
}

export function useQuery<TDef extends AnyCollectionDef, TIncluded extends object = {}>(
  target: TDef,
  query?: UseQueryInput<ShapeOf<TDef>>,
  options?: UseQueryOptions<ShapeOf<TDef>['data'] & TIncluded>,
): UseQueryResult<ShapeOf<TDef>['data'] & TIncluded>;
export function useQuery<TShape extends CollectionShape, TIncluded extends object = {}>(
  target: CollectionHandle<TShape>,
  query?: UseQueryInput<TShape>,
  options?: UseQueryOptions<TShape['data'] & TIncluded>,
): UseQueryResult<TShape['data'] & TIncluded>;
export function useQuery<TData extends object = Record<string, unknown>, TIncluded extends object = {}>(
  target: string,
  query?: UseQueryInput,
  options?: UseQueryOptions<TData & TIncluded>,
): UseQueryResult<TData & TIncluded>;
export function useQuery(target: LiveHookTarget, query?: UseQueryInput, options?: UseQueryOptions<unknown>): UseQueryResult<unknown> {
  const context = useTerraScaleContext();
  const database = options?.database ?? context.database;
  const cache = resolveLiveCache(context, options?.cache, options?.database);
  const name = hookTargetName(target);
  const handle = useMemo(() => handleFor(target, database), [target, database]);
  const scope = handle === null ? null : canonicalKey('rest-scope', name, [handle[sessionRevision], handle.projectId, handle.database]);
  const enabled = options?.enabled !== false;
  if (enabled && handle === null) {
    throw missingDatabaseError('useQuery()');
  }
  const request = toRequest(query);
  const key = canonicalKey('rest-query', scope ?? '', request);
  const keepPrevious = options?.keepPreviousData === true;
  const refetchOnFocus = options?.refetchOnFocus === true;
  const refetchOnReconnect = options?.refetchOnReconnect === true;
  const mounted = useMounted();
  const currentInputs: QueryInputs = { handle, request, scope, key, keepPrevious };
  const [state, setState] = useState<QueryState>(() => fromInitial(currentInputs, options?.initialData, enabled));
  const view = rekey(state, currentInputs, enabled);
  const viewRef = useRef(view);
  viewRef.current = view;
  const cursorRef = useRef<CursorMark>({ key: view.key, cursor: view.nextCursor, seen: NO_CURSORS });
  if (cursorRef.current.key !== view.key) {
    cursorRef.current = { key: view.key, cursor: view.nextCursor, seen: NO_CURSORS };
  }
  const inputsRef = useRef(currentInputs);
  inputsRef.current = currentInputs;
  const controllerRef = useRef<AbortController | null>(null);

  const execute = useCallback(
    async (mode: 'replace' | 'append'): Promise<void> => {
      const inputs = inputsRef.current;
      const mark = cursorRef.current;
      if (inputs.handle === null) {
        return;
      }
      if (mode === 'append' && (controllerRef.current !== null || mark.cursor === null || mark.key !== inputs.key)) {
        return;
      }
      controllerRef.current?.abort();
      const controller = new AbortController();
      controllerRef.current = controller;
      const requestKey = inputs.key;
      const body: QueryRequest =
        mode === 'append'
          ? compact({ ...inputs.request, offset: undefined, cursor: mark.cursor ?? undefined, includeTotal: false })
          : inputs.request;
      if (mounted.current) {
        setState((previous) => ({
          ...rekey(previous, inputs, true),
          fetching: true,
          fetchingNext: mode === 'append',
        }));
      }
      const result = await inputs.handle.runQuery(body, { signal: controller.signal });
      if (controller.signal.aborted) {
        if (controllerRef.current === null && mounted.current) {
          setState((previous) => (previous.fetching ? { ...previous, fetching: false, fetchingNext: false } : previous));
        }
        return;
      }
      if (controllerRef.current === controller) {
        controllerRef.current = null;
      }
      let repeated = false;
      if (result.ok) {
        const next = result.data.nextCursor;
        const seen = new Set(mode === 'append' && mark.key === requestKey ? mark.seen : NO_CURSORS);
        const sent = body.cursor;
        if (sent !== undefined && sent !== '') {
          seen.add(sent);
        }
        repeated = next !== undefined && next !== null && next !== '' && seen.has(next);
        cursorRef.current = { key: requestKey, cursor: next === undefined || next === '' || repeated ? null : next, seen };
      }
      if (!mounted.current) {
        return;
      }
      setState((previous) => {
        const base = rekey(previous, inputs, false);
        if (!result.ok) {
          return { ...base, error: result.error, fetching: false, fetchingNext: false };
        }
        const page = result.data;
        const items: readonly Row[] = mode === 'append' && base.items !== null ? [...base.items, ...page.items] : page.items;
        const next = page.nextCursor;
        const nextCursor = next === undefined || next === '' || repeated ? null : next;
        return {
          key: requestKey,
          scope: inputs.scope,
          items,
          total: typeof page.total === 'number' && page.total >= 0 ? page.total : mode === 'append' ? base.total : null,
          nextCursor,
          error: repeated ? repeatedCursorError() : null,
          fetching: false,
          fetchingNext: false,
          origin: 'fetch',
        };
      });
    },
    [mounted],
  );

  useEffect(() => {
    if (!enabled || scope === null) {
      return undefined;
    }
    const current = viewRef.current;
    if (!(current.key === key && current.origin === 'initial')) {
      void execute('replace');
    }
    return () => {
      const controller = controllerRef.current;
      controllerRef.current = null;
      controller?.abort();
    };
  }, [key, enabled, scope, execute]);

  useEffect(() => {
    if (!enabled || cache === null) {
      return undefined;
    }
    let active = true;
    let scheduled = false;
    const unsubscribe = cache.onInvalidate(name, () => {
      if (scheduled || !active) {
        return;
      }
      scheduled = true;
      queueMicrotask(() => {
        scheduled = false;
        if (active) {
          void execute('replace');
        }
      });
    });
    return () => {
      active = false;
      unsubscribe();
    };
  }, [cache, name, enabled, execute]);

  useEffect(() => {
    if (!enabled || (!refetchOnFocus && !refetchOnReconnect) || typeof window === 'undefined') {
      return undefined;
    }
    const refresh = (): void => {
      if (controllerRef.current === null) {
        void execute('replace');
      }
    };
    const onVisibility = (): void => {
      if (typeof document !== 'undefined' && document.visibilityState === 'visible') {
        refresh();
      }
    };
    if (refetchOnFocus) {
      window.addEventListener('focus', refresh);
      if (typeof document !== 'undefined') {
        document.addEventListener('visibilitychange', onVisibility);
      }
    }
    if (refetchOnReconnect) {
      window.addEventListener('online', refresh);
    }
    return () => {
      window.removeEventListener('focus', refresh);
      window.removeEventListener('online', refresh);
      if (typeof document !== 'undefined') {
        document.removeEventListener('visibilitychange', onVisibility);
      }
    };
  }, [enabled, refetchOnFocus, refetchOnReconnect, execute]);

  const refetch = useCallback(() => execute('replace'), [execute]);
  const fetchNextPage = useCallback(() => execute('append'), [execute]);
  return useMemo(
    () => ({
      items: view.items ?? EMPTY_ITEMS,
      total: view.total,
      hasNextPage: view.nextCursor !== null,
      nextCursor: view.nextCursor,
      isLoading: enabled && view.items === null && view.error === null,
      isFetching: enabled && view.fetching,
      isFetchingNextPage: enabled && view.fetchingNext,
      error: view.error,
      refetch,
      fetchNextPage,
    }),
    [view, enabled, refetch, fetchNextPage],
  );
}
