import { isRecord, type RequestOptions, type RequestPath, type Transport } from './http.js';
import { repeatedCursorError } from './pagination.js';
import { createSdkError, fail, ok, type SdkResult } from './result.js';
import type { StoredDocument } from './types.js';

export interface DatabaseExportOptions extends RequestOptions {
  readonly pageSize?: number;
}

export interface ExportedDocument extends StoredDocument {
  readonly collection: string;
}

function isDocument(value: unknown): value is ExportedDocument {
  return isRecord(value) && typeof value['collection'] === 'string' && typeof value['id'] === 'string'
    && typeof value['createdAt'] === 'string' && typeof value['updatedAt'] === 'string' && isRecord(value['data']);
}

function incomplete() {
  return fail(createSdkError('parse', 'incomplete_export', 'The database export was incomplete or malformed.'));
}

export async function* streamDocuments(
  transport: Transport,
  path: RequestPath,
  options?: DatabaseExportOptions,
): AsyncGenerator<SdkResult<ExportedDocument>, void, void> {
  const limit = options?.pageSize ?? 50_000;
  if (!Number.isInteger(limit) || limit < 1 || limit > 50_000) {
    yield fail(createSdkError('invalid', 'validation_error', 'pageSize must be an integer between 1 and 50000.'));
    return;
  }
  const revision = transport.sessionRevision;
  const seen = new Set<string>();
  let cursor: string | undefined;
  do {
    if (transport.sessionRevision !== revision) {
      yield fail(createSdkError('aborted', 'aborted', 'Session changed during export.'));
      return;
    }
    const opened = await transport.stream({
      method: 'GET', path, transfer: true, accept: 'application/x-ndjson',
      query: { limit: String(limit), cursor }, options,
    });
    if (!opened.ok) {
      yield opened;
      return;
    }
    const { response, classify, release } = opened.data;
    let reader: ReadableStreamDefaultReader<Uint8Array> | undefined;
    let ended = false;
    let count = 0;
    cursor = undefined;
    try {
      reader = response.body?.getReader();
      if (!reader) {
        yield incomplete();
        return;
      }
      const decoder = new TextDecoder('utf-8', { fatal: true });
      const pending: string[] = [];
      let pendingLength = 0;
      for (;;) {
        const chunk = await reader.read();
        const text = decoder.decode(chunk.value, { stream: !chunk.done });
        let offset = 0;
        for (let end = text.indexOf('\n'); end !== -1; end = text.indexOf('\n', offset)) {
          if (transport.sessionRevision !== revision || options?.signal?.aborted) {
            yield fail(createSdkError('aborted', 'aborted', 'Database export interrupted.'));
            return;
          }
          const tail = text.slice(offset, end);
          const line = pending.length === 0 ? tail : pending.join('') + tail;
          pending.length = 0;
          pendingLength = 0;
          offset = end + 1;
          if (ended || line.length > 16 * 1024 * 1024) {
            yield incomplete();
            return;
          }
          const row: unknown = JSON.parse(line);
          if (isRecord(row) && row['end'] === true && row['documents'] === count) {
            const next = row['nextCursor'];
            if (next !== undefined && (typeof next !== 'string' || !next || count === 0)) {
              yield incomplete();
              return;
            }
            cursor = next;
            ended = true;
          } else if (isDocument(row) && count < limit) {
            count++;
            yield ok(row);
          } else {
            yield incomplete();
            return;
          }
        }
        if (offset < text.length) {
          pending.push(text.slice(offset));
          pendingLength += text.length - offset;
        }
        if (pendingLength > 16 * 1024 * 1024 || chunk.done) break;
      }
      if (!ended || pending.length !== 0) {
        yield incomplete();
        return;
      }
    } catch (cause) {
      yield cause instanceof SyntaxError ? incomplete() : fail(classify(cause));
      return;
    } finally {
      release();
      await reader?.cancel().catch(() => undefined);
    }
    if (cursor !== undefined) {
      if (seen.has(cursor)) {
        yield fail(repeatedCursorError());
        return;
      }
      seen.add(cursor);
    }
  } while (cursor !== undefined);
}
