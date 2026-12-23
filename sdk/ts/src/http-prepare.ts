import { AFFINITY_HEADER } from './affinity.js';
import { activeMark, bookmarkScope, newerMark, type BookmarkMark } from './bookmark.js';
import { describe, inferContentType, invalidHeadersError } from './http-errors.js';
import { appendQuery } from './http-path.js';
import { isReadOnlyPostPath } from './read-cache-storage.js';
import { eligibleReadProjectKey, isInferredProjectPath } from './read-token.js';
import { databaseRouteKey } from './region-hint.js';
import type { CallSpec, PreparedRequest } from './request-types.js';
import { createSdkError, fail, ok, type SdkError, type SdkResult } from './result.js';

const JSON_MEDIA_TYPE = 'application/json';

const RUNS_ON_BUN = typeof (globalThis as { readonly Bun?: unknown }).Bun !== 'undefined';

function isWrite(method: CallSpec['method'], path: string): boolean {
  return method !== 'GET' && method !== 'HEAD' && !(method === 'POST' && (path.endsWith('/live') || isReadOnlyPostPath(path)));
}

export interface PrepareContext {
  readonly sessionRevision: number;
  readonly root: string;
  readonly filesRoot: string;
  readonly defaultHeaders: Readonly<Record<string, string>>;
  readonly hasDefaultHeaders: boolean;
  readonly headerError: SdkError | null;
  readonly defaultAccept: boolean;
  readonly defaultBookmark: boolean;
  readonly defaultIfNoneMatch: boolean;
  readonly forwardBookmarks: boolean;
  readonly credentials: RequestCredentials | undefined;
  readonly exclusiveAuth: boolean;
  readonly marks: ReadonlyMap<string, BookmarkMark>;
  readonly pinned: BookmarkMark | null;
  readonly affinity: string | null;
  readonly bookmarkHeader: string;
}

export function setRequestHeader(request: PreparedRequest, name: string, value: string | null): void {
  if (request.headerMap !== null) {
    if (value === null) {
      delete request.headerMap[name];
    } else {
      request.headerMap[name] = value;
    }
  } else if (request.headers !== null) {
    if (value === null) {
      request.headers.delete(name);
    } else {
      request.headers.set(name, value);
    }
  }
}

export function prepareRequest(ctx: PrepareContext, spec: CallSpec, accept: string): SdkResult<PreparedRequest> {
  const path = spec.path;
  if (typeof path !== 'string') {
    return fail(path.invalid);
  }
  if (ctx.headerError !== null) {
    return fail(ctx.headerError);
  }
  try {
    const customHeaders = spec.options?.headers;
    const scope = bookmarkScope(path);
    const scopedMark =
      ctx.forwardBookmarks && !ctx.defaultBookmark
        ? activeMark(ctx.marks.get(scope), Date.now())
        : null;
    const bookmark =
      ctx.forwardBookmarks && !ctx.defaultBookmark
        ? newerMark(scopedMark, ctx.pinned)
        : null;
    const affinity = ctx.affinity;
    let headerMap: Record<string, string> | null = null;
    let headers: Headers | null = null;
    let authOverride = false;
    let hasBookmark = bookmark !== null || ctx.defaultBookmark;
    let hasIfNoneMatch = ctx.defaultIfNoneMatch;
    if (customHeaders === undefined) {
      headerMap = ctx.hasDefaultHeaders ? { ...ctx.defaultHeaders } : {};
      if (spec.accept !== undefined) {
        headerMap['accept'] = spec.accept;
      } else if (!ctx.defaultAccept) {
        headerMap['accept'] = accept;
      }
      if (bookmark !== null) {
        headerMap[ctx.bookmarkHeader] = bookmark.raw;
      }
      if (affinity !== null) {
        headerMap[AFFINITY_HEADER] = affinity;
      }
    } else {
      const built = new Headers();
      if (ctx.hasDefaultHeaders) {
        for (const name in ctx.defaultHeaders) {
          built.set(name, ctx.defaultHeaders[name] as string);
        }
      }
      if (!ctx.defaultAccept) {
        built.set('accept', accept);
      }
      if (bookmark !== null) {
        built.set(ctx.bookmarkHeader, bookmark.raw);
      }
      if (affinity !== null) {
        built.set(AFFINITY_HEADER, affinity);
      }
      let parsed: Headers;
      try {
        parsed = new Headers(customHeaders);
      } catch {
        return fail(invalidHeadersError(customHeaders));
      }
      parsed.forEach((value, key) => {
        built.set(key, value);
        authOverride ||= key === 'authorization';
        hasBookmark ||= key === ctx.bookmarkHeader && value !== '';
        hasIfNoneMatch ||= key === 'if-none-match' && value !== '';
      });
      if (spec.accept !== undefined) {
        built.set('accept', spec.accept);
      }
      headers = built;
    }
    const init: RequestInit & { duplex?: 'half' } = {
      method: spec.method,
      headers: headerMap ?? (headers as Headers),
    };
    if (isWrite(spec.method, path)) {
      init.redirect = 'manual';
      if (spec.idempotent === false && RUNS_ON_BUN) {
        init.keepalive = false;
      }
    }
    if (ctx.credentials !== undefined) {
      init.credentials = ctx.credentials;
    }
    let stream: ReadableStream<Uint8Array> | null = null;
    if (spec.json !== undefined) {
      init.body = JSON.stringify(spec.json);
      if (headerMap !== null) {
        headerMap['content-type'] = JSON_MEDIA_TYPE;
      } else if (headers !== null) {
        headers.set('content-type', JSON_MEDIA_TYPE);
      }
    } else if (spec.body !== undefined) {
      const contentType = spec.contentType ?? inferContentType(spec.body);
      if (headerMap !== null) {
        headerMap['content-type'] = contentType;
      } else if (headers !== null) {
        headers.set('content-type', contentType);
      }
      if (typeof ReadableStream !== 'undefined' && spec.body instanceof ReadableStream) {
        stream = spec.body;
        init.duplex = 'half';
      }
      init.body = spec.body as BodyInit;
    }
    const buffered = spec.json === undefined && spec.body !== undefined && stream === null;
    const defaultRoot = spec.files === true ? ctx.filesRoot : ctx.root;
    const pathWithQuery =
      spec.encodedQuery !== undefined
        ? spec.encodedQuery === ''
          ? path
          : `${path}${spec.encodedQuery}`
        : spec.query === undefined
          ? path
          : appendQuery(path, spec.query);
    const dbKey = spec.files === true ? null : databaseRouteKey(path);
    const url = `${defaultRoot}${pathWithQuery}`;
    const eligibleProject = eligibleReadProjectKey(spec.method, path);
    const isDocumentRead = eligibleProject !== null;
    const readProjectKey = !hasBookmark && !authOverride && !ctx.exclusiveAuth ? eligibleProject : null;
    const inferredProject = isInferredProjectPath(path);
    const cacheMode = spec.options?.cache ?? 'default';
    return ok({
      url,
      revision: ctx.sessionRevision,
      defaultRoot,
      pathWithQuery,
      dbKey,
      init,
      headerMap,
      headers,
      stream,
      buffered,
      authOverride,
      scope,
      readProjectKey,
      credential: null,
      isDocumentRead,
      hasBookmark,
      hasIfNoneMatch,
      cacheMode,
      inferredProject,
    });
  } catch (cause) {
    return fail(createSdkError('invalid', 'invalid_request', `Failed to prepare request: ${describe(cause)}`, null, cause));
  }
}
