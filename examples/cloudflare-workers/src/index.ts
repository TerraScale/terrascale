import {
  buildCacheKey,
  errorResponse,
  finalizeMethodResponse,
  jsonResponse,
  matchEdgeCache,
  NO_STORE_CACHE_CONTROL,
  PUBLIC_CDN_CACHE_CONTROL,
  storeEdgeCache,
} from './cache.ts';
import {
  createReadDatabase,
  resolveDatabaseName,
  resolveWorkerConfig,
  toWorkerHttpError,
  type Env,
} from './env.ts';
import {
  ARTICLE_CATEGORIES,
  articles,
  isValidArticleId,
  MAX_ARTICLE_LIMIT,
  parseCategoryParam,
  parseLimitParam,
  parseSearchParam,
  PUBLIC_ARTICLE_GET_SELECT,
  PUBLIC_ARTICLE_SELECT,
  toPublicArticle,
  type PublicArticle,
} from './schema.ts';

const LIST_ALLOWED_PARAMS = new Set(['category', 'q', 'limit']);
const COUNT_ALLOWED_PARAMS = new Set(['category']);

function hasDisallowedParam(params: URLSearchParams, allowed: ReadonlySet<string>): string | null {
  for (const key of params.keys()) {
    if (!allowed.has(key)) {
      return key;
    }
  }
  return null;
}

async function handleListArticles(url: URL, env: Env, ctx: ExecutionContext): Promise<Response> {
  const disallowed = hasDisallowedParam(url.searchParams, LIST_ALLOWED_PARAMS);
  if (disallowed !== null) {
    return errorResponse(400, 'invalid_parameter', `Unsupported query parameter: ${disallowed}`);
  }
  const category = parseCategoryParam(url.searchParams.get('category'));
  if (!category.ok) {
    return errorResponse(400, 'invalid_category', category.message);
  }
  const limit = parseLimitParam(url.searchParams.get('limit'));
  if (!limit.ok) {
    return errorResponse(400, 'invalid_limit', limit.message);
  }
  const query = parseSearchParam(url.searchParams.get('q'));
  if (!query.ok) {
    return errorResponse(400, 'invalid_query', query.message);
  }

  const cacheParams: Record<string, string> = { limit: String(limit.value) };
  if (category.value !== null) {
    cacheParams['category'] = category.value;
  }
  if (query.value !== null) {
    cacheParams['q'] = query.value;
  }
  const cacheKey = buildCacheKey(url.origin, '/api/articles', cacheParams);
  const cached = await matchEdgeCache(cacheKey);
  if (cached !== null) {
    return cached;
  }

  const config = resolveWorkerConfig(env);
  if (!config.ok) {
    return errorResponse(config.error.status, config.error.code, config.error.message);
  }

  const col = createReadDatabase(config.data).collection(articles);
  const where = category.value === null ? { published: true } : { published: true, category: category.value };
  const result =
    query.value === null
      ? await col.list({
          where,
          sort: ['-published_at'],
          select: PUBLIC_ARTICLE_SELECT,
          limit: limit.value,
          includeTotal: false,
        })
      : await col.search(query.value, {
          where,
          select: PUBLIC_ARTICLE_SELECT,
          limit: limit.value,
          includeTotal: false,
        });

  if (!result.ok) {
    const mapped = toWorkerHttpError(result.error);
    return errorResponse(mapped.status, mapped.code, mapped.message);
  }

  const items: PublicArticle[] = [];
  for (const doc of result.data.items) {
    const publicDoc = toPublicArticle(doc);
    if (publicDoc !== null) {
      items.push(publicDoc);
    }
  }

  const response = jsonResponse(
    {
      items,
      limit: limit.value,
      category: category.value,
      query: query.value,
    },
    200,
    PUBLIC_CDN_CACHE_CONTROL,
  );
  storeEdgeCache(ctx, cacheKey, response);
  return response;
}

async function handleCountArticles(url: URL, env: Env, ctx: ExecutionContext): Promise<Response> {
  const disallowed = hasDisallowedParam(url.searchParams, COUNT_ALLOWED_PARAMS);
  if (disallowed !== null) {
    return errorResponse(400, 'invalid_parameter', `Unsupported query parameter: ${disallowed}`);
  }
  const category = parseCategoryParam(url.searchParams.get('category'));
  if (!category.ok) {
    return errorResponse(400, 'invalid_category', category.message);
  }

  const cacheParams: Record<string, string> = {};
  if (category.value !== null) {
    cacheParams['category'] = category.value;
  }
  const cacheKey = buildCacheKey(url.origin, '/api/articles/count', cacheParams);
  const cached = await matchEdgeCache(cacheKey);
  if (cached !== null) {
    return cached;
  }

  const config = resolveWorkerConfig(env);
  if (!config.ok) {
    return errorResponse(config.error.status, config.error.code, config.error.message);
  }

  const col = createReadDatabase(config.data).collection(articles);
  const where = category.value === null ? { published: true } : { published: true, category: category.value };
  const result = await col.count(where);
  if (!result.ok) {
    const mapped = toWorkerHttpError(result.error);
    return errorResponse(mapped.status, mapped.code, mapped.message);
  }

  const response = jsonResponse(
    {
      total: result.data,
      category: category.value,
    },
    200,
    PUBLIC_CDN_CACHE_CONTROL,
  );
  storeEdgeCache(ctx, cacheKey, response);
  return response;
}

async function handleGetArticle(url: URL, rawId: string, env: Env, ctx: ExecutionContext): Promise<Response> {
  if (Array.from(url.searchParams.keys()).length > 0) {
    return errorResponse(400, 'invalid_parameter', 'This endpoint does not accept query parameters.');
  }
  let id: string;
  try {
    id = decodeURIComponent(rawId);
  } catch {
    return errorResponse(400, 'invalid_id', 'Invalid article identifier.');
  }
  if (!isValidArticleId(id)) {
    return errorResponse(400, 'invalid_id', 'Invalid article identifier.');
  }

  const cacheKey = buildCacheKey(url.origin, `/api/articles/${encodeURIComponent(id)}`);
  const cached = await matchEdgeCache(cacheKey);
  if (cached !== null) {
    return cached;
  }

  const config = resolveWorkerConfig(env);
  if (!config.ok) {
    return errorResponse(config.error.status, config.error.code, config.error.message);
  }

  const col = createReadDatabase(config.data).collection(articles);
  const result = await col.get(id, { select: PUBLIC_ARTICLE_GET_SELECT });
  if (!result.ok) {
    const mapped = toWorkerHttpError(result.error);
    return errorResponse(mapped.status, mapped.code, mapped.message);
  }
  if (result.data.data.published !== true) {
    return errorResponse(404, 'not_found', 'The requested public resource was not found.');
  }
  const item = toPublicArticle(result.data);
  if (item === null) {
    return errorResponse(404, 'not_found', 'The requested public resource was not found.');
  }

  const response = jsonResponse({ item }, 200, PUBLIC_CDN_CACHE_CONTROL);
  storeEdgeCache(ctx, cacheKey, response);
  return response;
}

const worker: ExportedHandler<Env> = {
  async fetch(request, env, ctx): Promise<Response> {
    if (request.method !== 'GET' && request.method !== 'HEAD') {
      return errorResponse(405, 'method_not_allowed', 'Only GET and HEAD methods are allowed.', {
        allow: 'GET, HEAD',
      });
    }

    const url = new URL(request.url);
    const pathname = url.pathname;
    let response: Response;

    if (pathname === '/') {
      response = jsonResponse(
        {
          name: 'terrascale-cloudflare-workers-starter',
          endpoints: ['/health', '/api/articles', '/api/articles/count', '/api/articles/:id'],
          categories: ARTICLE_CATEGORIES,
          maxLimit: MAX_ARTICLE_LIMIT,
        },
        200,
        PUBLIC_CDN_CACHE_CONTROL,
      );
    } else if (pathname === '/health') {
      const config = resolveWorkerConfig(env);
      const database = resolveDatabaseName(env.TS_DATABASE) ?? 'main';
      response = jsonResponse({ ok: true, configured: config.ok, database }, 200, NO_STORE_CACHE_CONTROL);
    } else if (pathname === '/api/articles') {
      response = await handleListArticles(url, env, ctx);
    } else if (pathname === '/api/articles/count') {
      response = await handleCountArticles(url, env, ctx);
    } else if (pathname.startsWith('/api/articles/')) {
      const remainder = pathname.slice('/api/articles/'.length);
      if (remainder.length === 0 || remainder.includes('/')) {
        response = errorResponse(404, 'not_found', 'Route not found.');
      } else {
        response = await handleGetArticle(url, remainder, env, ctx);
      }
    } else {
      response = errorResponse(404, 'not_found', 'Route not found.');
    }

    return finalizeMethodResponse(request.method, response);
  },
};

export default worker;
