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
  const request: SearchRequest = {
    query,
    ...(idsOnly ? { idsOnly } : {}),
    ...(options?.match === undefined ? {} : { match: options.match }),
    ...(options?.languages === undefined || options.languages.length === 0 ? {} : { languages: [...options.languages] }),
    ...(options?.scores === undefined || idsOnly ? {} : { scores: options.scores }),
    ...(options?.vector === undefined ? {} : { vector: options.vector }),
    ...(options?.limit === undefined ? {} : { limit: options.limit }),
    ...(options?.offset === undefined ? {} : { offset: options.offset }),
    ...(options?.where === undefined ? {} : { where: resolveFilter(options.where) }),
    ...(options?.include === undefined || options.include.length === 0 ? {} : { include: options.include.map(toIncludeSpec) }),
    ...(options?.select === undefined || options.select.length === 0 ? {} : { select: [...options.select] }),
    ...(options?.includeTotal === undefined ? {} : { includeTotal: options.includeTotal }),
  };
  const encodedQuery = trySearchGetQuery(request);
  return encodedQuery !== null
    ? transport.json<TAnswer>({ method: 'GET', path, encodedQuery, options })
    : transport.json<TAnswer>({ method: 'POST', path, idempotent: true, json: request, options });
}
