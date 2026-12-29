import { createSdkError, type SdkError } from './result.js';

export type QueryParams = Readonly<Record<string, string | undefined>>;

export interface InvalidPath {
  readonly invalid: SdkError;
}

export type RequestPath = string | InvalidPath;

export function pathOf(...segments: readonly string[]): RequestPath {
  let out = '';
  for (let i = 0; i < segments.length; i++) {
    const segment = segments[i] as string;
    const status = checkSegment(segment);
    if (status === 0) {
      out += `/${segment}`;
    } else if (status === 1) {
      out += `/${encodeURIComponent(segment)}`;
    } else {
      return invalidPath(`Invalid path segment ${JSON.stringify(segment)}: ${status}`);
    }
  }
  return out === '' ? '/' : out;
}

export function scopedPath(projectId: string | undefined, ...rest: readonly string[]): RequestPath {
  return projectId === undefined || projectId === '' ? pathOf(...rest) : pathOf('projects', projectId, ...rest);
}

export function projectArgs<T>(first: string | T | undefined, second: T | undefined): readonly [string | undefined, T | undefined] {
  if (typeof first === 'string') {
    return [first, second];
  }
  return first === undefined ? [undefined, second] : [undefined, first];
}

export function keyPath(key: string): RequestPath {
  let start = 0;
  while (start < key.length && key.charCodeAt(start) === 47) {
    start++;
  }
  if (start === key.length) {
    return invalidPath('Object key must not be empty.');
  }
  const trimmed = start === 0 ? key : key.slice(start);
  let out = '';
  const parts = trimmed.split('/');
  for (let i = 0; i < parts.length; i++) {
    const segment = parts[i] as string;
    const status = checkSegment(segment);
    if (status === 0) {
      out = i === 0 ? segment : `${out}/${segment}`;
    } else if (status === 1) {
      const enc = encodeURIComponent(segment);
      out = i === 0 ? enc : `${out}/${enc}`;
    } else {
      return invalidPath(`Invalid object key ${JSON.stringify(key)}: ${status}`);
    }
  }
  return out;
}

export function joinPath(base: RequestPath, tail: RequestPath): RequestPath {
  if (typeof base !== 'string') {
    return base;
  }
  if (typeof tail !== 'string') {
    return tail;
  }
  return `${base}/${tail}`;
}

export function appendStatic(base: RequestPath, suffix: string): RequestPath {
  return typeof base === 'string' ? `${base}${suffix}` : base;
}

export function appendSegment(base: RequestPath, segment: string): RequestPath {
  if (typeof base !== 'string') {
    return base;
  }
  const status = checkSegment(segment);
  if (status === 0) {
    return `${base}/${segment}`;
  }
  if (status === 1) {
    return `${base}/${encodeURIComponent(segment)}`;
  }
  return invalidPath(`Invalid path segment ${JSON.stringify(segment)}: ${status}`);
}

export function isValidPath(path: RequestPath): path is string {
  return typeof path === 'string';
}

function checkSegment(segment: string): 0 | 1 | string {
  const length = segment.length;
  if (length === 0) {
    return 'empty path segments are not allowed.';
  }
  if (length <= 2 && (segment === '.' || segment === '..')) {
    return "'.' and '..' path segments are not allowed.";
  }
  let needsEncode = false;
  let hasControl = false;
  let hasLone = false;
  for (let index = 0; index < length; index++) {
    const code = segment.charCodeAt(index);
    if (
      (code >= 65 && code <= 90) ||
      (code >= 97 && code <= 122) ||
      (code >= 48 && code <= 57) ||
      code === 45 ||
      code === 46 ||
      code === 95 ||
      code === 126
    ) {
      continue;
    }
    if (code === 92) {
      return 'backslashes are not allowed.';
    }
    needsEncode = true;
    if (code <= 0x1f || code === 0x7f) {
      hasControl = true;
    } else if (code >= 0xd800 && code <= 0xdfff) {
      const trail = code <= 0xdbff && index + 1 < length ? segment.charCodeAt(index + 1) : 0;
      if (trail < 0xdc00 || trail > 0xdfff) {
        hasLone = true;
      } else {
        index++;
      }
    }
  }
  if (hasControl) {
    return 'control characters are not allowed.';
  }
  if (hasLone) {
    return 'lone UTF-16 surrogates are not allowed.';
  }
  return needsEncode ? 1 : 0;
}

function invalidPath(message: string): InvalidPath {
  return { invalid: createSdkError('invalid', 'validation_error', message) };
}

export function buildUrl(baseUrl: string, path: string, query?: QueryParams): string {
  return appendQuery(`${trimTrailingSlashes(baseUrl)}${path}`, query);
}

export function trimTrailingSlashes(value: string): string {
  let end = value.length;
  while (end > 0 && value.charCodeAt(end - 1) === 47) {
    end--;
  }
  return end === value.length ? value : value.slice(0, end);
}

export function appendQuery(url: string, query: QueryParams | undefined): string {
  if (query === undefined) {
    return url;
  }
  let search = '';
  for (const key in query) {
    if (!Object.prototype.hasOwnProperty.call(query, key)) {
      continue;
    }
    const value = query[key];
    if (value === undefined) {
      continue;
    }
    search += `${search === '' ? '?' : '&'}${formEncode(key)}=${formEncode(value)}`;
  }
  return search === '' ? url : `${url}${search}`;
}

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
