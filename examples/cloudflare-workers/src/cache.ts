export const PUBLIC_CDN_CACHE_CONTROL = 'public, max-age=30, s-maxage=60, stale-while-revalidate=300';
export const NO_STORE_CACHE_CONTROL = 'no-store';

function defaultEdgeCache(): Cache | null {
  if (typeof caches === 'undefined') {
    return null;
  }
  const storage = caches as CacheStorage & { readonly default?: Cache };
  return storage.default ?? null;
}

export function buildCacheKey(origin: string, pathname: string, params?: Readonly<Record<string, string>>): Request {
  const url = new URL(pathname, origin);
  if (params !== undefined) {
    const keys = Object.keys(params).sort();
    for (const key of keys) {
      const value = params[key];
      if (value !== undefined && value !== '') {
        url.searchParams.set(key, value);
      }
    }
  }
  return new Request(url.toString(), { method: 'GET' });
}

export async function matchEdgeCache(cacheKey: Request): Promise<Response | null> {
  const cache = defaultEdgeCache();
  if (cache === null) {
    return null;
  }
  const hit = await cache.match(cacheKey);
  return hit ?? null;
}

export function storeEdgeCache(ctx: ExecutionContext, cacheKey: Request, response: Response): void {
  const cache = defaultEdgeCache();
  if (cache === null) {
    return;
  }
  ctx.waitUntil(cache.put(cacheKey, response.clone()));
}

export function jsonResponse(
  payload: unknown,
  status: number,
  cacheControl: string,
  extraHeaders?: Readonly<Record<string, string>>,
): Response {
  const headers = new Headers({
    'content-type': 'application/json; charset=utf-8',
    'cache-control': cacheControl,
    'x-content-type-options': 'nosniff',
    'referrer-policy': 'strict-origin-when-cross-origin',
    'x-frame-options': 'DENY',
    vary: 'Accept-Encoding',
  });
  if (extraHeaders !== undefined) {
    for (const [key, value] of Object.entries(extraHeaders)) {
      headers.set(key, value);
    }
  }
  return new Response(JSON.stringify(payload), { status, headers });
}

export function errorResponse(
  status: number,
  code: string,
  message: string,
  extraHeaders?: Readonly<Record<string, string>>,
): Response {
  return jsonResponse({ error: { code, message } }, status, NO_STORE_CACHE_CONTROL, extraHeaders);
}

export function finalizeMethodResponse(method: string, response: Response): Response {
  if (method !== 'HEAD') {
    return response;
  }
  return new Response(null, { status: response.status, headers: response.headers });
}
