import { appendQuery, type QueryParams } from './http-path.js';
import type { FilterNode, IncludeSpec, QueryRequest, SearchRequest, SortSpec } from './types.js';

export const MAX_GET_QUERY_LENGTH = 2048;

const DEFAULT_QUERY_LIMIT = 50;

const DEFAULT_SEARCH_LIMIT = 20;

function serializeValue(value: unknown, stack: object[]): string | undefined | null {
  if (value === null) {
    return 'null';
  }
  switch (typeof value) {
    case 'string':
      return JSON.stringify(value);
    case 'number':
      return Number.isFinite(value) ? String(value) : 'null';
    case 'boolean':
      return value ? 'true' : 'false';
    case 'undefined':
    case 'function':
    case 'symbol':
      return undefined;
    case 'bigint':
      return null;
    default:
      break;
  }
  const object = value as object;
  const toJSON: unknown = (object as { readonly toJSON?: unknown }).toJSON;
  if (typeof toJSON === 'function') {
    return serializeValue((toJSON as (this: object) => unknown).call(object), stack);
  }
  if (stack.includes(object)) {
    return null;
  }
  stack.push(object);
  try {
    if (Array.isArray(object)) {
      let text = '[';
      for (let index = 0; index < object.length; index++) {
        if (index > 0) {
          text += ',';
        }
        const element = serializeValue(object[index], stack);
        if (element === null) {
          return null;
        }
        text += element === undefined ? 'null' : element;
      }
      return `${text}]`;
    }
    const record = object as Readonly<Record<string, unknown>>;
    const keys = Object.keys(record).sort();
    let text = '{';
    let first = true;
    for (const key of keys) {
      const encoded = serializeValue(record[key], stack);
      if (encoded === null) {
        return null;
      }
      if (encoded === undefined) {
        continue;
      }
      if (!first) {
        text += ',';
      }
      first = false;
      text += `${JSON.stringify(key)}:${encoded}`;
    }
    return `${text}}`;
  } finally {
    stack.pop();
  }
}

export function canonicalJson(value: unknown): string | null {
  const result = serializeValue(value, []);
  return result === undefined ? null : result;
}

function isSimpleToken(value: string): boolean {
  return value.length > 0 && value.trim() === value && !value.includes(',');
}

function encodeIncludes(includes: readonly IncludeSpec[] | undefined): string | null | undefined {
  if (includes === undefined || includes.length === 0) {
    return undefined;
  }
  const names: string[] = [];
  for (const spec of includes) {
    if (
      spec.as !== undefined ||
      spec.where !== undefined ||
      (spec.sort !== undefined && spec.sort.length > 0) ||
      spec.limit !== undefined ||
      (spec.include !== undefined && spec.include.length > 0) ||
      !isSimpleToken(spec.relation)
    ) {
      return null;
    }
    names.push(spec.relation);
  }
  return names.join(',');
}

function encodeSorts(sorts: readonly SortSpec[] | undefined): string | null | undefined {
  if (sorts === undefined || sorts.length === 0) {
    return undefined;
  }
  const entries: string[] = [];
  for (const spec of sorts) {
    if (
      !isSimpleToken(spec.field) ||
      spec.field.startsWith('-') ||
      spec.field.startsWith('+') ||
      (spec.direction !== 'Asc' && spec.direction !== 'Desc')
    ) {
      return null;
    }
    entries.push(spec.direction === 'Desc' ? `-${spec.field}` : spec.field);
  }
  return entries.join(',');
}

function encodeSelect(select: readonly string[] | undefined): string | null | undefined {
  if (select === undefined || select.length === 0) {
    return undefined;
  }
  for (const field of select) {
    if (!isSimpleToken(field)) {
      return null;
    }
  }
  return select.join(',');
}

function encodeIfFits(params: QueryParams): string | null {
  const encoded = appendQuery('', params);
  return encoded.length === 0 || encoded.length - 1 <= MAX_GET_QUERY_LENGTH ? encoded : null;
}

function buildQueryParams(request: QueryRequest): QueryParams | null {
  const include = encodeIncludes(request.include);
  if (include === null) {
    return null;
  }
  const sort = encodeSorts(request.sort);
  if (sort === null) {
    return null;
  }
  const select = encodeSelect(request.select);
  if (select === null) {
    return null;
  }
  if (request.limit !== undefined && !Number.isInteger(request.limit)) {
    return null;
  }
  if (request.offset !== undefined && !Number.isInteger(request.offset)) {
    return null;
  }
  let where: string | undefined;
  if (request.where !== undefined) {
    const serialized = canonicalJson(request.where);
    if (serialized === null) {
      return null;
    }
    where = serialized;
  }
  const cursor = request.cursor !== undefined && request.cursor !== '' ? request.cursor : undefined;
  const includeTotal = request.includeTotal === false ? 'false' : undefined;
  const limit = request.limit !== undefined && request.limit !== DEFAULT_QUERY_LIMIT ? String(request.limit) : undefined;
  const offset = request.offset !== undefined && request.offset !== 0 ? String(request.offset) : undefined;
  return {
    cursor,
    include,
    includeTotal,
    limit,
    offset,
    select,
    sort,
    where,
  };
}

export function tryQueryGetQuery(request: QueryRequest): string | null {
  const params = buildQueryParams(request);
  return params === null ? null : encodeIfFits(params);
}

export function tryQueryGetParams(request: QueryRequest): QueryParams | null {
  const params = buildQueryParams(request);
  return params !== null && encodeIfFits(params) !== null ? params : null;
}

function buildSearchParams(request: SearchRequest): QueryParams | null {
  const include = encodeIncludes(request.include);
  if (include === null) {
    return null;
  }
  const select = encodeSelect(request.select);
  if (select === null) {
    return null;
  }
  if (request.limit !== undefined && !Number.isInteger(request.limit)) {
    return null;
  }
  if (request.offset !== undefined && !Number.isInteger(request.offset)) {
    return null;
  }
  let where: string | undefined;
  if (request.where !== undefined) {
    const serialized = canonicalJson(request.where);
    if (serialized === null) {
      return null;
    }
    where = serialized;
  }
  const includeTotal = request.includeTotal === false ? 'false' : undefined;
  const limit = request.limit !== undefined && request.limit !== DEFAULT_SEARCH_LIMIT ? String(request.limit) : undefined;
  const offset = request.offset !== undefined && request.offset !== 0 ? String(request.offset) : undefined;
  return {
    include,
    includeTotal,
    limit,
    offset,
    q: request.query,
    select,
    where,
  };
}

export function trySearchGetQuery(request: SearchRequest): string | null {
  const params = buildSearchParams(request);
  return params === null ? null : encodeIfFits(params);
}

export function trySearchGetParams(request: SearchRequest): QueryParams | null {
  const params = buildSearchParams(request);
  return params !== null && encodeIfFits(params) !== null ? params : null;
}

export function tryCountGetQuery(where: FilterNode | undefined): string | null {
  if (where === undefined) {
    return '';
  }
  const serialized = canonicalJson(where);
  if (serialized === null) {
    return null;
  }
  return encodeIfFits({ where: serialized });
}

export function tryCountGetParams(where: FilterNode | undefined): QueryParams | null {
  if (where === undefined) {
    return {};
  }
  const serialized = canonicalJson(where);
  if (serialized === null) {
    return null;
  }
  const params: QueryParams = { where: serialized };
  return encodeIfFits(params) !== null ? params : null;
}
