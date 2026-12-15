export const liveIdentity = Symbol();

export const watchSourceOf = Symbol();

export const ownsWatch = Symbol();

export interface LiveCacheIdentity {
  readonly scope: object;
  readonly key: string;
  revision(): number;
}

export function liveCacheIdentity(scope: { readonly sessionRevision: number }, projectId: string, database: string): LiveCacheIdentity {
  return { scope, key: JSON.stringify([projectId, database]), revision: () => scope.sessionRevision };
}

export function sameLiveCacheIdentity(left: LiveCacheIdentity, right: LiveCacheIdentity): boolean {
  return left.scope === right.scope && left.key === right.key;
}

export function identityOf(database: object): LiveCacheIdentity | undefined {
  return (database as { readonly [liveIdentity]?: LiveCacheIdentity })[liveIdentity];
}

export function watchCacheError(collection: string | undefined): Error {
  return new Error(
    collection === undefined
      ? 'LiveQueryCache.acquireWatch() needs a query builder created by collection.query().'
      : `This LiveQueryCache belongs to a different database than the query on "${collection}". Create the cache from the same database.`,
  );
}
