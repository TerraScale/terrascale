import { type QueryParams } from './http-path.js';
import type { FilterNode, IncludeSpec, QueryRequest, SearchRequest, SortSpec } from './types.js';

export const MAX_GET_QUERY_LENGTH = 2048;

const DEFAULT_QUERY_LIMIT = 50;

const DEFAULT_SEARCH_LIMIT = 20;

const FORM_UNSAFE = /%20|[!'()~]/g;

function formEscape(match: string): string {
  return match === '%20' ? '+' : `%${match.charCodeAt(0).toString(16).toUpperCase()}`;
}

function isFormSafe(value: string): boolean {
  for (let index = 0; index < value.length; index++) {
    const code = value.charCodeAt(index);
    if (
      (code >= 65 && code <= 90) ||
      (code >= 97 && code <= 122) ||
      (code >= 48 && code <= 57) ||
      code === 42 ||
      code === 45 ||
      code === 46 ||
      code === 95
    ) {
      continue;
    }
    return false;
  }
  return true;
}

function formEncode(value: string): string {
  if (isFormSafe(value)) {
    return value;
  }
  let encoded: string;
  try {
    encoded = encodeURIComponent(value);
  } catch {
    return new URLSearchParams([['', value]]).toString().slice(1);
  }
  return encoded.replace(FORM_UNSAFE, formEscape);
}

function isSorted(keys: string[]): boolean {
  for (let i = 1; i < keys.length; i++) {
    if ((keys[i - 1] as string) > (keys[i] as string)) {
      return false;
    }
  }
  return true;
}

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
      const len = object.length;
      if (len === 0) {
        return '[]';
      }
      let text = '[';
      for (let index = 0; index < len; index++) {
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
    const keys = Object.keys(record);
    const keyLen = keys.length;
    if (keyLen === 0) {
      return '{}';
    }
    if (keyLen > 1 && !isSorted(keys)) {
      keys.sort();
    }
    let text = '{';
    let first = true;
    for (let i = 0; i < keyLen; i++) {
      const key = keys[i] as string;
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
  const len = value.length;
  if (len === 0) {
    return false;
  }
  const first = value.charCodeAt(0);
  const last = value.charCodeAt(len - 1);
  if (first <= 32 || last <= 32 || first >= 160 || last >= 160) {
    if (value.trim() !== value) {
      return false;
    }
  }
  return value.indexOf(',') === -1;
}

function encodeIncludes(includes: readonly IncludeSpec[] | undefined): string | null | undefined {
  if (includes === undefined || includes.length === 0) {
    return undefined;
  }
  const len = includes.length;
  if (len === 1) {
    const spec = includes[0] as IncludeSpec;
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
    return spec.relation;
  }
  let out = '';
  for (let i = 0; i < len; i++) {
    const spec = includes[i] as IncludeSpec;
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
    out = i === 0 ? spec.relation : `${out},${spec.relation}`;
  }
  return out;
}

function encodeSorts(sorts: readonly SortSpec[] | undefined): string | null | undefined {
  if (sorts === undefined || sorts.length === 0) {
    return undefined;
  }
  const len = sorts.length;
  if (len === 1) {
    const spec = sorts[0] as SortSpec;
    const field = spec.field;
    if (
      spec.expr !== undefined ||
      !isSimpleToken(field) ||
      field.charCodeAt(0) === 45 ||
      field.charCodeAt(0) === 43 ||
      (spec.direction !== 'Asc' && spec.direction !== 'Desc')
    ) {
      return null;
    }
    return spec.direction === 'Desc' ? `-${field}` : field;
  }
  let out = '';
  for (let i = 0; i < len; i++) {
    const spec = sorts[i] as SortSpec;
    const field = spec.field;
    if (
      spec.expr !== undefined ||
      !isSimpleToken(field) ||
      field.charCodeAt(0) === 45 ||
      field.charCodeAt(0) === 43 ||
      (spec.direction !== 'Asc' && spec.direction !== 'Desc')
    ) {
      return null;
    }
    const token = spec.direction === 'Desc' ? `-${field}` : field;
    out = i === 0 ? token : `${out},${token}`;
  }
  return out;
}

function encodeSelect(select: readonly string[] | undefined): string | null | undefined {
  if (select === undefined || select.length === 0) {
    return undefined;
  }
  const len = select.length;
  if (len === 1) {
    const field = select[0] as string;
    return isSimpleToken(field) ? field : null;
  }
  let out = '';
  for (let i = 0; i < len; i++) {
    const field = select[i] as string;
    if (!isSimpleToken(field)) {
      return null;
    }
    out = i === 0 ? field : `${out},${field}`;
  }
  return out;
}

function encodeQueryFields(
  cursor: string | undefined,
  include: string | undefined,
  includeTotal: string | undefined,
  limit: string | undefined,
  offset: string | undefined,
  select: string | undefined,
  sort: string | undefined,
  where: string | undefined,
): string | null {
  let out = '';
  if (cursor !== undefined) {
    out += `?cursor=${formEncode(cursor)}`;
  }
  if (include !== undefined) {
    out += `${out === '' ? '?' : '&'}include=${formEncode(include)}`;
  }
  if (includeTotal !== undefined) {
    out += `${out === '' ? '?' : '&'}includeTotal=${includeTotal}`;
  }
  if (limit !== undefined) {
    out += `${out === '' ? '?' : '&'}limit=${limit}`;
  }
  if (offset !== undefined) {
    out += `${out === '' ? '?' : '&'}offset=${offset}`;
  }
  if (select !== undefined) {
    out += `${out === '' ? '?' : '&'}select=${formEncode(select)}`;
  }
  if (sort !== undefined) {
    out += `${out === '' ? '?' : '&'}sort=${formEncode(sort)}`;
  }
  if (where !== undefined) {
    out += `${out === '' ? '?' : '&'}where=${formEncode(where)}`;
  }
  return out.length === 0 || out.length - 1 <= MAX_GET_QUERY_LENGTH ? out : null;
}

export function tryQueryGetQuery(request: QueryRequest): string | null {
  if (request.computed !== undefined && request.computed.length > 0) {
    return null;
  }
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
  return encodeQueryFields(cursor, include, includeTotal, limit, offset, select, sort, where);
}

export function tryQueryGetParams(request: QueryRequest): QueryParams | null {
  if (request.computed !== undefined && request.computed.length > 0) {
    return null;
  }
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
  if (encodeQueryFields(cursor, include, includeTotal, limit, offset, select, sort, where) === null) {
    return null;
  }
  return { cursor, include, includeTotal, limit, offset, select, sort, where };
}

export function trySearchGetQuery(request: SearchRequest): string | null {
  if (request.vector !== undefined) {
    return null;
  }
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
  let out = '';
  const add = (key: string, value: string): void => {
    out += `${out === '' ? '?' : '&'}${key}=${value}`;
  };
  if (request.idsOnly === true) {
    add('idsOnly', 'true');
  }
  if (include !== undefined) {
    add('include', formEncode(include));
  }
  if (request.includeTotal === false) {
    add('includeTotal', 'false');
  }
  if (request.languages !== undefined && request.languages.length > 0) {
    add('languages', formEncode(request.languages.join(',')));
  }
  if (request.limit !== undefined && request.limit !== DEFAULT_SEARCH_LIMIT) {
    add('limit', String(request.limit));
  }
  if (request.match === 'any') {
    add('match', 'any');
  }
  if (request.offset !== undefined && request.offset !== 0) {
    add('offset', String(request.offset));
  }
  if (request.query !== undefined) {
    add('q', formEncode(request.query));
  }
  if (request.scores === true) {
    add('scores', 'true');
  }
  if (select !== undefined) {
    add('select', formEncode(select));
  }
  if (where !== undefined) {
    add('where', formEncode(where));
  }
  return out.length === 0 || out.length - 1 <= MAX_GET_QUERY_LENGTH ? out : null;
}

export function tryCountGetQuery(where: FilterNode | undefined): string | null {
  if (where === undefined) {
    return '';
  }
  const serialized = canonicalJson(where);
  if (serialized === null) {
    return null;
  }
  const out = `?where=${formEncode(serialized)}`;
  return out.length - 1 <= MAX_GET_QUERY_LENGTH ? out : null;
}
