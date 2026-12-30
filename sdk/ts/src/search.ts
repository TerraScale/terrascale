import { trySearchGetQuery } from './canonical-query.js';
import { resolveFilter, type FilterInput } from './filter.js';
import type { RequestOptions, RequestPath, Transport } from './http.js';
import { toIncludeSpec, type IncludeInput } from './query.js';
import type { SdkResult } from './result.js';
import type { SearchLanguage, SearchMatch, SearchRequest, SearchVector } from './types.js';

export interface SearchOptions<TField extends string = string, TRelation extends string = string> extends RequestOptions {
  readonly limit?: number;
  readonly offset?: number;
  readonly where?: FilterInput<TField, TRelation>;
  readonly include?: readonly IncludeInput[];
  readonly select?: readonly TField[];
  readonly includeTotal?: boolean;
  readonly match?: SearchMatch;
  readonly languages?: readonly SearchLanguage[];
  readonly scores?: boolean;
  readonly vector?: SearchVector;
}

export type SearchIdsOptions<TField extends string = string, TRelation extends string = string> = Omit<
  SearchOptions<TField, TRelation>,
  'include' | 'select' | 'scores'
>;

export function runSearch<TAnswer>(
  transport: Transport,
  path: RequestPath,
  query: string,
  options: SearchOptions | undefined,
  idsOnly: boolean,
): Promise<SdkResult<TAnswer>> {
  const request: { -readonly [K in keyof SearchRequest]: SearchRequest[K] } = { query };
  if (idsOnly) request.idsOnly = true;
  if (options !== undefined) {
    const { match, languages, scores, vector, limit, offset, where, include, select, includeTotal } = options;
    if (match !== undefined) request.match = match;
    if (languages !== undefined && languages.length > 0) request.languages = [...languages];
    if (scores !== undefined && !idsOnly) request.scores = scores;
    if (vector !== undefined) request.vector = vector;
    if (limit !== undefined) request.limit = limit;
    if (offset !== undefined) request.offset = offset;
    if (where !== undefined) request.where = resolveFilter(where);
    if (include !== undefined && include.length > 0) request.include = include.map(toIncludeSpec);
    if (select !== undefined && select.length > 0) request.select = [...select];
    if (includeTotal !== undefined) request.includeTotal = includeTotal;
  }
  const encodedQuery = trySearchGetQuery(request);
  return encodedQuery !== null
    ? transport.json<TAnswer>({ method: 'GET', path, encodedQuery, options })
    : transport.json<TAnswer>({ method: 'POST', path, idempotent: true, json: request, options });
}
