import type { CollectionHandle } from '../collection.js';
import type { QueryWatchSource } from '../query.js';
import type { CollectionShape } from '../schema.js';
import type { QueryRequest } from '../types.js';
import { canonicalKey, LiveQueryCache, type LiveCacheDatabase } from './cache.js';
import type { LiveCacheIdentity } from './identity.js';

interface SharedCache {
  readonly revision: number;
  readonly cache: LiveQueryCache;
}

const SCOPED_CACHE_LIMIT = 32;

const sharedCaches = new WeakMap<object, Map<string, SharedCache>>();

function watchKey(collection: string, revision: number, request: QueryRequest): string {
  return canonicalKey('watch', collection, {
    revision,
    where: request.where,
    sort: request.sort,
    include: request.include,
    select: request.select,
    limit: request.limit,
    total: request.includeTotal === true ? true : undefined,
    offset: request.offset !== undefined && request.offset > 0 ? request.offset : undefined,
    cursor: request.cursor,
  });
}

function prune(caches: Map<string, SharedCache>): void {
  for (const [key, entry] of caches) {
    if (entry.cache.isClosed || entry.cache.size === 0) {
      caches.delete(key);
    }
  }
}

export function sharedLiveCache(database: LiveCacheDatabase, identity: LiveCacheIdentity): LiveQueryCache {
  const revision = identity.revision();
  let caches = sharedCaches.get(identity.scope);
  if (caches === undefined) {
    caches = new Map();
    sharedCaches.set(identity.scope, caches);
  }
  const existing = caches.get(identity.key);
  if (existing !== undefined && existing.revision === revision && !existing.cache.isClosed) {
    return existing.cache;
  }
  caches.delete(identity.key);
  if (caches.size >= SCOPED_CACHE_LIMIT) {
    prune(caches);
  }
  const cache = new LiveQueryCache(database);
  caches.set(identity.key, { revision, cache });
  return cache;
}

export function createWatchSource<TShape extends CollectionShape>(
  collection: CollectionHandle<TShape>,
  database: LiveCacheDatabase,
  identity: LiveCacheIdentity,
): QueryWatchSource<TShape> {
  return {
    collection: collection.name,
    database,
    identity,
    key: (builder) => watchKey(collection.name, identity.revision(), builder.toRequest()),
    sharedCache: () => sharedLiveCache(database, identity),
    open: (session, builder) => session.query(collection, () => builder),
    watch: (builder, options) => collection.live(() => builder, options),
  };
}
