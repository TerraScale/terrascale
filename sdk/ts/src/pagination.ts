import { isRecord, type RequestOptions } from './http.js';
import { createSdkError, fail, ok, type SdkResult } from './result.js';
import type { Page } from './types-account.js';

export interface PageOptions extends RequestOptions {
  readonly limit?: number;
  readonly cursor?: string | null;
}

export function pageQuery(options: PageOptions | undefined): Readonly<Record<string, string | undefined>> {
  const cursor = options?.cursor;
  return {
    limit: options?.limit === undefined ? undefined : String(options.limit),
    cursor: cursor === undefined || cursor === null || cursor === '' ? undefined : cursor,
  };
}

export function unwrapPage<T>(result: SdkResult<unknown>, key = 'items'): SdkResult<Page<T>> {
  if (!result.ok) {
    return result;
  }
  const body = result.data;
  if (isRecord(body) && Array.isArray(body[key])) {
    const next = body['nextCursor'];
    return ok({ items: body[key] as T[], nextCursor: typeof next === 'string' && next !== '' ? next : null });
  }
  return fail(createSdkError('parse', 'parse_error', `Expected a JSON object with an "${key}" array.`, null, body));
}

export interface CursorPage<T> {
  readonly items: readonly T[];
  readonly nextCursor?: string | null;
  readonly hasMore?: boolean;
}

export async function* streamCursorPages<T, TPage extends CursorPage<T> = CursorPage<T>>(
  fetchPage: (cursor: string | undefined) => Promise<SdkResult<TPage>>,
  initialCursor?: string,
): AsyncGenerator<SdkResult<TPage>, void, void> {
  const seen = new Set<string>();
  let cursor = initialCursor === undefined || initialCursor === '' ? undefined : initialCursor;
  if (cursor !== undefined) {
    seen.add(cursor);
  }
  for (;;) {
    const page = await fetchPage(cursor);
    yield page;
    if (!page.ok || page.data.hasMore === false) {
      return;
    }
    const next = page.data.nextCursor;
    if (next === undefined || next === null || next === '' || seen.has(next)) {
      return;
    }
    seen.add(next);
    cursor = next;
  }
}
