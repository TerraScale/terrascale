import { resolveFilter, type FilterInput } from './filter.js';
import type { RequestOptions, RequestPath, Transport } from './http.js';
import { createSdkError, fail, type SdkResult } from './result.js';

export const VECTOR_SEARCH_MAX_LIMIT = 1000;

export const VECTOR_SEARCH_MAX_DIMENSIONS = 4096;

export interface VectorSearchOptions<TField extends string = string, TRelation extends string = string> extends RequestOptions {
  readonly where?: FilterInput<TField, TRelation>;
  readonly limit?: number;
}

export interface VectorSearchHit {
  readonly id: string;
  readonly score: number;
}

export interface VectorSearchResponse {
  readonly items: readonly VectorSearchHit[];
}

function invalid(message: string): Promise<SdkResult<never>> {
  return Promise.resolve(fail(createSdkError('invalid', 'validation_error', message, null)));
}

export function runVectorSearch(
  transport: Transport,
  path: RequestPath,
  field: string,
  vector: readonly number[],
  options: VectorSearchOptions | undefined,
): Promise<SdkResult<VectorSearchResponse>> {
  if (typeof field !== 'string' || field.trim().length === 0) {
    return invalid('field must be a non-empty field name.');
  }
  if (!Array.isArray(vector) || vector.length === 0) {
    return invalid('vector must be a non-empty array of numbers.');
  }
  if (vector.length > VECTOR_SEARCH_MAX_DIMENSIONS) {
    return invalid(`vector must contain at most ${VECTOR_SEARCH_MAX_DIMENSIONS} dimensions.`);
  }
  for (let index = 0; index < vector.length; index++) {
    const value = vector[index];
    if (typeof value !== 'number' || !Number.isFinite(value)) {
      return invalid('vector must contain only finite numbers.');
    }
  }
  const limit = options?.limit;
  if (limit !== undefined && (!Number.isInteger(limit) || limit < 1 || limit > VECTOR_SEARCH_MAX_LIMIT)) {
    return invalid(`limit must be an integer between 1 and ${VECTOR_SEARCH_MAX_LIMIT}.`);
  }
  return transport.json<VectorSearchResponse>({
    method: 'POST',
    path,
    idempotent: true,
    json: {
      field,
      vector: [...vector],
      ...(options?.where === undefined ? {} : { where: resolveFilter(options.where) }),
      ...(limit === undefined ? {} : { limit }),
    },
    options,
  });
}
