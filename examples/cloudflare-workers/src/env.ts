import { createClient, type DatabaseClient, type SdkError } from '@terrascale/sdk';

const DEFAULT_TS_URL = 'https://terrascale.tech';
const DEFAULT_TS_DATABASE = 'main';
const DATABASE_NAME_PATTERN = /^[a-zA-Z0-9_-]{1,64}$/;
const REQUEST_TIMEOUT_MS = 10_000;

export interface Env {
  readonly TS_URL?: string;
  readonly TS_DATABASE?: string;
  readonly TS_KEY?: string;
}

export interface WorkerHttpError {
  readonly status: number;
  readonly code: string;
  readonly message: string;
}

export interface ResolvedWorkerConfig {
  readonly url: string;
  readonly database: string;
  readonly apiKey: string;
}

export type WorkerConfigResult =
  | { readonly ok: true; readonly data: ResolvedWorkerConfig }
  | { readonly ok: false; readonly error: WorkerHttpError };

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

export function resolveDatabaseName(raw: string | undefined): string | null {
  const value = (raw ?? DEFAULT_TS_DATABASE).trim();
  return DATABASE_NAME_PATTERN.test(value) ? value : null;
}

export function resolveWorkerConfig(env: Env): WorkerConfigResult {
  const url = resolveUrl(env.TS_URL);
  if (url === null) {
    return {
      ok: false,
      error: { status: 503, code: 'invalid_configuration', message: 'TS_URL must be a valid http or https URL.' },
    };
  }
  const database = resolveDatabaseName(env.TS_DATABASE);
  if (database === null) {
    return {
      ok: false,
      error: { status: 503, code: 'invalid_configuration', message: 'TS_DATABASE contains invalid characters.' },
    };
  }
  const apiKey = (env.TS_KEY ?? '').trim();
  if (apiKey.length === 0) {
    return {
      ok: false,
      error: { status: 503, code: 'not_configured', message: 'Worker secret TS_KEY is not configured.' },
    };
  }
  return { ok: true, data: { url, database, apiKey } };
}

export function createReadDatabase(config: ResolvedWorkerConfig): DatabaseClient {
  const client = createClient({
    url: config.url,
    apiKey: config.apiKey,
    forwardBookmarks: false,
    timeoutMs: REQUEST_TIMEOUT_MS,
  });
  return client.db(config.database);
}

export function toWorkerHttpError(error: SdkError): WorkerHttpError {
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
