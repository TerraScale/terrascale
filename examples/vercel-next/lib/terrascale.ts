import 'server-only';
import { createClient, type DatabaseClient, type SdkError, type TerraScaleClient } from '@terrascale/sdk';
import {
  articles,
  DEFAULT_ARTICLE_LIMIT,
  isValidArticleId,
  MAX_ARTICLE_LIMIT,
  PUBLIC_ARTICLE_GET_SELECT,
  PUBLIC_ARTICLE_SELECT,
  toPublicArticle,
  type ArticleCategory,
  type PublicArticle,
} from './schema';

const DEFAULT_TS_URL = 'https://terrascale.tech';
const DEFAULT_TS_DATABASE = 'main';
const DATABASE_NAME_PATTERN = /^[a-zA-Z0-9_-]{1,64}$/;
const REQUEST_TIMEOUT_MS = 10_000;

export const PUBLIC_CDN_CACHE_CONTROL = 'public, s-maxage=60, stale-while-revalidate=300';
export const NO_STORE_CACHE_CONTROL = 'no-store';

export interface RuntimeConfigStatus {
  readonly configured: boolean;
  readonly database: string;
}

export interface PublicHttpError {
  readonly status: number;
  readonly code: string;
  readonly message: string;
}

export type ServerReadResult<T> =
  | { readonly ok: true; readonly data: T }
  | { readonly ok: false; readonly error: PublicHttpError };

export interface PublicCatalogPayload {
  readonly items: readonly PublicArticle[];
  readonly total: number;
  readonly limit: number;
  readonly category: ArticleCategory | null;
  readonly query: string | null;
}

interface ServerConfig {
  readonly url: string;
  readonly database: string;
  readonly apiKey: string;
}

let cachedKey = '';
let cachedClient: TerraScaleClient | null = null;

function resolveUrl(raw: string | undefined): string | null {
  const value = (raw ?? DEFAULT_TS_URL).trim();
  try {
    const parsed = new URL(value);
    if (parsed.protocol !== 'https:' && parsed.protocol !== 'http:') {
      return null;
    }
    return parsed.origin + parsed.pathname.replace(/\/+$/, '');
  } catch {
    return null;
  }
}

function resolveDatabase(raw: string | undefined): string | null {
  const value = (raw ?? DEFAULT_TS_DATABASE).trim();
  return DATABASE_NAME_PATTERN.test(value) ? value : null;
}

function resolveServerConfig(): ServerReadResult<ServerConfig> {
  const url = resolveUrl(process.env.TS_URL);
  if (url === null) {
    return {
      ok: false,
      error: { status: 503, code: 'invalid_configuration', message: 'TS_URL must be a valid http or https URL.' },
    };
  }
  const database = resolveDatabase(process.env.TS_DATABASE);
  if (database === null) {
    return {
      ok: false,
      error: { status: 503, code: 'invalid_configuration', message: 'TS_DATABASE contains invalid characters.' },
    };
  }
  const apiKey = (process.env.TS_KEY ?? '').trim();
  if (apiKey.length === 0) {
    return {
      ok: false,
      error: { status: 503, code: 'not_configured', message: 'Server environment variable TS_KEY is not configured.' },
    };
  }
  return { ok: true, data: { url, database, apiKey } };
}

function getReadDatabase(config: ServerConfig): DatabaseClient {
  const cacheIdentity = `${config.url}\0${config.apiKey}`;
  if (cachedClient === null || cachedKey !== cacheIdentity) {
    cachedClient = createClient({
      url: config.url,
      apiKey: config.apiKey,
      forwardBookmarks: false,
      timeoutMs: REQUEST_TIMEOUT_MS,
    });
    cachedKey = cacheIdentity;
  }
  return cachedClient.db(config.database);
}

export function getRuntimeConfigStatus(): RuntimeConfigStatus {
  const resolved = resolveServerConfig();
  const database = resolveDatabase(process.env.TS_DATABASE) ?? DEFAULT_TS_DATABASE;
  return { configured: resolved.ok, database };
}

export function toPublicHttpError(error: SdkError): PublicHttpError {
  switch (error.category) {
    case 'validation':
    case 'invalid':
      return { status: 400, code: 'bad_request', message: 'The request parameters are invalid.' };
    case 'unauthorized':
    case 'forbidden':
      return { status: 502, code: 'upstream_auth_error', message: 'Upstream database credentials were rejected.' };
    case 'not_found':
      return { status: 404, code: 'not_found', message: 'The requested public resource was not found.' };
    case 'conflict':
      return { status: 409, code: 'conflict', message: 'The requested resource could not be read due to a conflict.' };
    case 'plan_limit_exceeded':
    case 'rate_limited':
      return { status: 503, code: 'rate_limited', message: 'The upstream database is temporarily rate limited.' };
    case 'payload_too_large':
      return { status: 502, code: 'upstream_error', message: 'The upstream response exceeded allowed bounds.' };
    case 'service_unavailable':
    case 'network':
    case 'timeout':
    case 'aborted':
      return { status: 503, code: 'upstream_unavailable', message: 'The upstream database is temporarily unavailable.' };
    case 'server':
    case 'parse':
    case 'unexpected':
      return { status: 502, code: 'upstream_error', message: 'The upstream database returned an unexpected response.' };
  }
}

export async function getPublicCatalog(options?: {
  readonly category?: ArticleCategory | null;
  readonly query?: string | null;
  readonly limit?: number;
}): Promise<ServerReadResult<PublicCatalogPayload>> {
  const config = resolveServerConfig();
  if (!config.ok) {
    return config;
  }
  const category = options?.category ?? null;
  const query = options?.query ?? null;
  const limit = Math.min(Math.max(Math.trunc(options?.limit ?? DEFAULT_ARTICLE_LIMIT), 1), MAX_ARTICLE_LIMIT);
  const col = getReadDatabase(config.data).collection(articles);
  const where = category === null ? { published: true } : { published: true, category };

  const [listResult, countResult] = await Promise.all([
    query === null
      ? col.list({
          where,
          sort: ['-published_at'],
          select: PUBLIC_ARTICLE_SELECT,
          limit,
          includeTotal: false,
        })
      : col.search(query, {
          where,
          select: PUBLIC_ARTICLE_SELECT,
          limit,
          includeTotal: false,
        }),
    col.count(where),
  ]);

  if (!listResult.ok) {
    return { ok: false, error: toPublicHttpError(listResult.error) };
  }
  if (!countResult.ok) {
    return { ok: false, error: toPublicHttpError(countResult.error) };
  }

  const items: PublicArticle[] = [];
  for (const doc of listResult.data.items) {
    const publicDoc = toPublicArticle(doc);
    if (publicDoc !== null) {
      items.push(publicDoc);
    }
  }

  return {
    ok: true,
    data: {
      items,
      total: countResult.data,
      limit,
      category,
      query,
    },
  };
}

export async function getPublicArticle(id: string): Promise<ServerReadResult<PublicArticle>> {
  if (!isValidArticleId(id)) {
    return { ok: false, error: { status: 400, code: 'invalid_id', message: 'Invalid article identifier.' } };
  }
  const config = resolveServerConfig();
  if (!config.ok) {
    return config;
  }
  const col = getReadDatabase(config.data).collection(articles);
  const result = await col.get(id, { select: PUBLIC_ARTICLE_GET_SELECT });
  if (!result.ok) {
    return { ok: false, error: toPublicHttpError(result.error) };
  }
  if (result.data.data.published !== true) {
    return { ok: false, error: { status: 404, code: 'not_found', message: 'The requested public resource was not found.' } };
  }
  const article = toPublicArticle(result.data);
  if (article === null) {
    return { ok: false, error: { status: 404, code: 'not_found', message: 'The requested public resource was not found.' } };
  }
  return { ok: true, data: article };
}
