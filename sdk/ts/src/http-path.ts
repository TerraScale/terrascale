import { createSdkError, type SdkError } from './result.js';

export type QueryParams = Readonly<Record<string, string | undefined>>;

export interface InvalidPath {
  readonly invalid: SdkError;
}

export type RequestPath = string | InvalidPath;

export function pathOf(...segments: readonly string[]): RequestPath {
  const encoded: string[] = [];
  for (const segment of segments) {
    const problem = segmentProblem(segment);
    if (problem !== null) {
      return invalidPath(`Invalid path segment ${JSON.stringify(segment)}: ${problem}`);
    }
    encoded.push(encodeURIComponent(segment));
  }
  return `/${encoded.join('/')}`;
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
  const trimmed = key.replace(/^\/+/, '');
  if (trimmed === '') {
    return invalidPath('Object key must not be empty.');
  }
  const encoded: string[] = [];
  for (const segment of trimmed.split('/')) {
    const problem = segmentProblem(segment);
    if (problem !== null) {
      return invalidPath(`Invalid object key ${JSON.stringify(key)}: ${problem}`);
    }
    encoded.push(encodeURIComponent(segment));
  }
  return encoded.join('/');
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
  const problem = segmentProblem(segment);
  if (problem !== null) {
    return invalidPath(`Invalid path segment ${JSON.stringify(segment)}: ${problem}`);
  }
  return `${base}/${encodeURIComponent(segment)}`;
}

export function isValidPath(path: RequestPath): path is string {
  return typeof path === 'string';
}

function segmentProblem(segment: string): string | null {
  if (segment === '') {
    return 'empty path segments are not allowed.';
  }
  if (segment === '.' || segment === '..') {
    return "'.' and '..' path segments are not allowed.";
  }
  let hasControl = false;
  let hasLone = false;
  const length = segment.length;
  for (let index = 0; index < length; index++) {
    const code = segment.charCodeAt(index);
    if (code === 92) {
      return 'backslashes are not allowed.';
    }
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
  return null;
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
