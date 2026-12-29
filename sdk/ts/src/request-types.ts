import type { HttpMethod, QueryParams, RequestOptions, RequestPath, UploadBody } from './http.js';
import type { ReadCacheEntryMeta, ReadCacheMode } from './read-cache.js';

export interface CallSpec {
  readonly method: HttpMethod;
  readonly path: RequestPath;
  readonly query?: QueryParams | undefined;
  readonly encodedQuery?: string | undefined;
  readonly json?: unknown;
  readonly body?: UploadBody | undefined;
  readonly contentType?: string | undefined;
  readonly accept?: string | undefined;
  readonly allowStatus?: readonly number[] | undefined;
  readonly idempotent?: boolean | undefined;
  readonly atomicWrite?: boolean;
  readonly transfer?: boolean | undefined;
  readonly files?: boolean | undefined;
  readonly options?: RequestOptions | undefined;
  readonly batchInternal?: boolean | undefined;
  readonly backgroundRevalidation?: boolean | undefined;
  readonly onCacheMeta?: ((meta: ReadCacheEntryMeta | null) => void) | undefined;
}

export type JsonRequestOptions = Omit<CallSpec, 'method' | 'path'>;

export interface RevalidationContext {
  readonly scopeHash: string;
  readonly routeKey: string;
  readonly data: unknown;
  readonly etag: string;
  readonly sizeBytes: number;
  readonly writeGeneration: number;
  readonly maxExpiresAtMs: number | null;
}

export type PreparedRequest = {
  url: string;
  readonly revision: number;
  readonly defaultRoot: string;
  readonly pathWithQuery: string;
  readonly dbKey: string | null;
  readonly init: RequestInit & { duplex?: 'half' };
  readonly headerMap: Record<string, string> | null;
  readonly headers: Headers | null;
  readonly stream: ReadableStream<Uint8Array> | null;
  readonly buffered: boolean;
  readonly authOverride: boolean;
  readonly scope: string;
  readonly readProjectKey: string | null;
  credential: string | null;
  readonly isDocumentRead: boolean;
  readonly readRouteKey: string;
  readonly hasBookmark: boolean;
  readonly hasIfNoneMatch: boolean;
  readonly cacheMode: ReadCacheMode;
  readonly inferredProject: boolean;
};
