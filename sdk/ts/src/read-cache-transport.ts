import type { ReadDiagnostics } from './diagnostics.js';
import type { RequestOptions, SessionState } from './http.js';
import { inspectTokenExpiry, type ReadCache, type ReadCacheEntryMeta } from './read-cache.js';
import { parseEdgeReadToken, READ_TOKEN_HEADER } from './read-token.js';
import type { CallSpec, PreparedRequest, RevalidationContext } from './request-types.js';

export function isCoalesceSafeOptions(options: RequestOptions | undefined): boolean {
  if (options === undefined) {
    return true;
  }
  return (
    options.signal === undefined &&
    options.timeoutMs === undefined &&
    options.progressTimeoutMs === undefined &&
    options.maxAttempts === undefined &&
    options.headers === undefined &&
    (options.cache === undefined || options.cache === 'default')
  );
}

export interface ResolvedCacheScope {
  readonly scopeHash: string;
  readonly maxExpiresAtMs: number | null;
}

export interface CacheWriteContext {
  readonly scopeHash: string;
  readonly writeGeneration: number;
  readonly maxExpiresAtMs: number | null;
}

export function minExpiry(left: number | null, right: number | null): number | null {
  if (left === null) {
    return right;
  }
  return right === null ? left : Math.min(left, right);
}

function bearerFromHeader(header: string): string | null {
  const trimmed = header.trim();
  return trimmed.slice(0, 7).toLowerCase() === 'bearer ' ? trimmed.slice(7).trim() : null;
}

export async function resolveTransportCacheScope(
  cache: ReadCache | null,
  root: string,
  auth: SessionState,
  defaultAuth: string | null,
  defaultHeaders: Readonly<Record<string, string>>,
  external: AbortSignal | undefined,
): Promise<ResolvedCacheScope | null> {
  if (cache === null || external?.aborted === true) {
    return null;
  }
  if (auth.token !== null) {
    if (auth.token === '') {
      return null;
    }
    const expiry = inspectTokenExpiry(auth.token);
    if (expiry.expired) {
      return null;
    }
    const scopeHash = cache.deriveScopeHash({ origin: root, authKind: 'token', credential: auth.token, defaultHeaders });
    return scopeHash === null ? null : { scopeHash, maxExpiresAtMs: expiry.expiresAtMs };
  }
  if (auth.exclusive === true) {
    return null;
  }
  if (auth.source !== undefined) {
    const fetched = await auth.source.get();
    if (!fetched.ok || fetched.data === null || fetched.data === '') {
      return null;
    }
    const expiry = inspectTokenExpiry(fetched.data);
    if (expiry.expired) {
      return null;
    }
    const scopeHash = cache.deriveScopeHash({ origin: root, authKind: 'token', credential: fetched.data, defaultHeaders });
    return scopeHash === null ? null : { scopeHash, maxExpiresAtMs: expiry.expiresAtMs };
  }
  if (auth.apiKey !== null && auth.apiKey !== '') {
    const scopeHash = cache.deriveScopeHash({ origin: root, authKind: 'apikey', credential: auth.apiKey, defaultHeaders });
    return scopeHash === null ? null : { scopeHash, maxExpiresAtMs: null };
  }
  if (defaultAuth !== null) {
    const expiry = inspectTokenExpiry(bearerFromHeader(defaultAuth));
    if (expiry.expired) {
      return null;
    }
    const scopeHash = cache.deriveScopeHash({ origin: root, authKind: 'header', credential: defaultAuth, defaultHeaders });
    return scopeHash === null ? null : { scopeHash, maxExpiresAtMs: expiry.expiresAtMs };
  }
  const scopeHash = cache.deriveScopeHash({ origin: root, authKind: 'none', credential: '', defaultHeaders });
  return scopeHash === null ? null : { scopeHash, maxExpiresAtMs: null };
}

export async function finalizeReadCacheSuccess(
  cache: ReadCache | null,
  diagnostics: ReadDiagnostics,
  spec: CallSpec,
  request: PreparedRequest,
  sameSession: boolean,
  transport: { readonly writeGeneration: number },
  cacheContext: CacheWriteContext | null,
  revalidation: RevalidationContext | null,
  responseHeaders: Headers | null,
  responseStatus: number | null,
  notModified: boolean,
  data: unknown,
  usedEdgeTokenExpiresAtMs: number | null,
): Promise<void> {
  if (cache === null || responseHeaders === null) {
    spec.onCacheMeta?.(null);
    return;
  }
  const returnedEdgeToken = parseEdgeReadToken(responseHeaders.get(READ_TOKEN_HEADER));
  const returnedEdgeExpMs = returnedEdgeToken === null ? null : returnedEdgeToken.expiresAt * 1000;
  const tokenBoundMs = minExpiry(usedEdgeTokenExpiresAtMs, returnedEdgeExpMs);

  if (notModified && revalidation !== null) {
    diagnostics.recordCacheRevalidation(revalidation.routeKey, true, revalidation.sizeBytes);
    if (sameSession && transport.writeGeneration === revalidation.writeGeneration) {
      await cache.refreshOnNotModified(
        revalidation.scopeHash,
        revalidation.routeKey,
        revalidation.data,
        revalidation.etag,
        responseHeaders,
        minExpiry(revalidation.maxExpiresAtMs, tokenBoundMs),
        undefined,
        () => transport.writeGeneration !== revalidation.writeGeneration,
      );
    }
    spec.onCacheMeta?.(null);
    return;
  }

  if (revalidation !== null) {
    diagnostics.recordCacheRevalidation(revalidation.routeKey, false, 0);
  }

  if (
    cacheContext === null ||
    responseStatus !== 200 ||
    !sameSession ||
    transport.writeGeneration !== cacheContext.writeGeneration
  ) {
    spec.onCacheMeta?.(null);
    return;
  }

  const meta: ReadCacheEntryMeta | null = await cache.storeResponse(
    cacheContext.scopeHash,
    request.readRouteKey,
    data,
    responseHeaders,
    minExpiry(cacheContext.maxExpiresAtMs, tokenBoundMs),
    cacheContext.writeGeneration,
    undefined,
    request.revision,
    () => transport.writeGeneration !== cacheContext.writeGeneration,
  );
  spec.onCacheMeta?.(meta);
}
