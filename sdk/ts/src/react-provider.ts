'use client';
import { createContext, createElement, useContext, useEffect, useMemo, useRef, type ReactElement, type ReactNode } from 'react';
import type { TerraScaleClient } from './client.js';
import { sessionRevision } from './collection.js';
import type { DatabaseClient } from './database.js';
import { createLiveCache, DEFAULT_LIVE_CACHE_GRACE_MS, type LiveCacheOptions, type LiveQueryCache } from './live/index.js';
import { liveIdentity, sameLiveCacheIdentity, type LiveCacheIdentity } from './live/identity.js';
import { sharedLiveCache } from './live/watch.js';

export interface TerraScaleProviderProps {
  readonly client?: TerraScaleClient | undefined;
  readonly database?: DatabaseClient | string | undefined;
  readonly cache?: LiveQueryCache | undefined;
  readonly liveOptions?: LiveCacheOptions | undefined;
  readonly children?: ReactNode | undefined;
}

export interface TerraScaleContextValue {
  readonly client: TerraScaleClient | null;
  readonly database: DatabaseClient | null;
  readonly cache: LiveQueryCache | null;
}

export interface UseLiveCacheOptions {
  readonly cache?: LiveQueryCache | undefined;
  readonly database?: DatabaseClient | undefined;
}

interface OwnedCache {
  readonly revision: number;
  readonly database: DatabaseClient;
  readonly cache: LiveQueryCache;
  timer: ReturnType<typeof setTimeout> | undefined;
}

const EMPTY_CONTEXT: TerraScaleContextValue = Object.freeze({ client: null, database: null, cache: null });

const TerraScaleContext = createContext<TerraScaleContextValue>(EMPTY_CONTEXT);

TerraScaleContext.displayName = 'TerraScaleContext';

function sharedCache(database: DatabaseClient): LiveQueryCache {
  return sharedLiveCache(database, database[liveIdentity]);
}

export function isContextDatabase(context: TerraScaleContextValue, identity: LiveCacheIdentity): boolean {
  return context.database !== null && sameLiveCacheIdentity(context.database[liveIdentity], identity);
}

function closeDelay(options: LiveCacheOptions | undefined): number {
  const grace = options?.graceMs;
  return grace !== undefined && Number.isFinite(grace) && grace >= 0 ? grace : DEFAULT_LIVE_CACHE_GRACE_MS;
}

function sameDatabase(left: DatabaseClient, right: DatabaseClient): boolean {
  return left === right || sameLiveCacheIdentity(left[liveIdentity], right[liveIdentity]);
}

function nextOwned(
  current: OwnedCache | null,
  database: DatabaseClient | null,
  enabled: boolean,
  options: LiveCacheOptions | undefined,
): OwnedCache | null {
  if (!enabled || database === null) {
    return null;
  }
  if (current !== null && sameDatabase(current.database, database) && current.revision === database[sessionRevision] && !current.cache.isClosed) {
    return current;
  }
  return { database, revision: database[sessionRevision], cache: createLiveCache(database, options), timer: undefined };
}

function useOwnedCache(database: DatabaseClient | null, enabled: boolean, options: LiveCacheOptions | undefined): LiveQueryCache | null {
  const holder = useRef<OwnedCache | null>(null);
  const owned = nextOwned(holder.current, database, enabled, options);
  if (owned !== null) {
    holder.current = owned;
  }
  useEffect(() => {
    if (owned === null) {
      return undefined;
    }
    if (owned.timer !== undefined) {
      clearTimeout(owned.timer);
      owned.timer = undefined;
    }
    return () => {
      if (owned.timer !== undefined) {
        clearTimeout(owned.timer);
      }
      owned.timer = setTimeout(() => {
        owned.timer = undefined;
        if (holder.current === owned) {
          holder.current = null;
        }
        owned.cache.close();
      }, closeDelay(options));
    };
  }, [owned]);
  return owned?.cache ?? null;
}

function resolveDatabase(
  client: TerraScaleClient | null,
  database: DatabaseClient | string | undefined,
  inherited: DatabaseClient | null,
): DatabaseClient | null {
  if (database === undefined) {
    return inherited;
  }
  if (typeof database !== 'string') {
    return database;
  }
  if (client === null) {
    throw new Error(
      `<TerraScaleProvider database="${database}"> needs a client to resolve the database name. Pass client={createClient(...)} or pass a DatabaseClient instance as database.`,
    );
  }
  return client.db(database);
}

export function TerraScaleProvider(props: TerraScaleProviderProps): ReactElement {
  const parent = useContext(TerraScaleContext);
  const client = props.client ?? parent.client;
  const inherit = props.client === undefined && props.database === undefined;
  const databaseProp = props.database;
  const inheritedDatabase = inherit ? parent.database : null;
  const database = useMemo(
    () => resolveDatabase(client, databaseProp, inheritedDatabase),
    [client, databaseProp, inheritedDatabase],
  );
  const inheritCache = inherit && props.cache === undefined;
  const owned = useOwnedCache(database, props.cache === undefined && !inheritCache, props.liveOptions);
  const cache = props.cache ?? (inheritCache ? parent.cache : owned);
  const value = useMemo<TerraScaleContextValue>(() => ({ client, database, cache }), [client, database, cache]);
  return createElement(TerraScaleContext.Provider, { value }, props.children);
}

export function useTerraScaleContext(): TerraScaleContextValue {
  return useContext(TerraScaleContext);
}

export function resolveLiveCache(
  context: TerraScaleContextValue,
  cache: LiveQueryCache | undefined,
  database: DatabaseClient | undefined,
): LiveQueryCache | null {
  if (cache !== undefined) {
    return cache;
  }
  if (database !== undefined && database !== context.database && !isContextDatabase(context, database[liveIdentity])) {
    return sharedCache(database);
  }
  if (context.cache !== null && !context.cache.isClosed) {
    return context.cache;
  }
  const fallback = database ?? context.database;
  return fallback === null ? null : sharedCache(fallback);
}

export function missingDatabaseError(hook: string): Error {
  return new Error(
    `${hook} could not find a TerraScale database. Wrap the component in <TerraScaleProvider client={client} database="name">, or pass { database: client.db("name") } to the hook.`,
  );
}

export function useTerraScale(): TerraScaleClient {
  const client = useContext(TerraScaleContext).client;
  if (client === null) {
    throw new Error(
      'useTerraScale() could not find a TerraScaleClient. Wrap the component tree in <TerraScaleProvider client={createClient({ url })}>.',
    );
  }
  return client;
}

export function useDatabase(override?: DatabaseClient): DatabaseClient {
  const context = useContext(TerraScaleContext);
  const database = override ?? context.database;
  if (database === null) {
    throw missingDatabaseError('useDatabase()');
  }
  return database;
}

export function useLiveCache(options?: UseLiveCacheOptions): LiveQueryCache {
  const context = useContext(TerraScaleContext);
  const cache = resolveLiveCache(context, options?.cache, options?.database);
  if (cache === null) {
    throw missingDatabaseError('useLiveCache()');
  }
  return cache;
}
