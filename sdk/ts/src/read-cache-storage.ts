import { isRecord } from './http-errors.js';
import { parseEdgeReadToken } from './read-token.js';

export type ReadCacheStorageKind = 'memory' | 'localStorage' | 'sessionStorage';

export interface ReadCacheStorage {
  get(key: string): string | null | undefined | Promise<string | null | undefined>;
  set(key: string, value: string): void | Promise<void>;
  delete(key: string): void | Promise<void>;
  keys?(): Iterable<string> | Promise<Iterable<string>>;
  clear?(): void | Promise<void>;
}

export interface ScopeIndexItem {
  readonly k: string;
  readonly p: string;
  readonly db: string;
  readonly col: string;
  readonly id: string | null;
  readonly rel: boolean;
  readonly tags: readonly string[];
  readonly exp: number;
  readonly swr: number;
  readonly at: number;
}

export interface ParsedReadRoute {
  readonly project: string;
  readonly database: string;
  readonly collection: string;
  readonly docId: string | null;
  readonly hasRelations: boolean;
}

export type MutationTarget =
  | { readonly kind: 'doc_write'; readonly project: string; readonly database: string; readonly collection: string; readonly docId: string }
  | { readonly kind: 'doc_delete'; readonly project: string; readonly database: string; readonly collection: string; readonly docId: string }
  | { readonly kind: 'col_insert'; readonly project: string; readonly database: string; readonly collection: string; readonly docId: string | null }
  | { readonly kind: 'col_write'; readonly project: string; readonly database: string; readonly collection: string }
  | { readonly kind: 'col_delete'; readonly project: string; readonly database: string; readonly collection: string }
  | { readonly kind: 'db_write'; readonly project: string; readonly database: string }
  | { readonly kind: 'project_write'; readonly project: string }
  | { readonly kind: 'auth_revoke' };

export const DEFAULT_READ_CACHE_TTL_MS = 30_000;
export const DEFAULT_READ_CACHE_MAX_ENTRIES = 500;
export const DEFAULT_READ_CACHE_MAX_ENTRY_BYTES = 262_144;
export const DEFAULT_READ_CACHE_NAMESPACE = 'default';
export const READ_CACHE_KEY_ROOT = 'ts:rc:v1';

const TEXT_DECODER = new TextDecoder();
const TEXT_ENCODER = new TextEncoder();

const READ_DOC_PATH = /^(?:\/projects\/([^/?]+))?\/databases\/([^/?]+)\/collections\/([^/?]+)\/documents\/([^/?]+)$/;
const READ_POST_PATH = /^(?:\/projects\/([^/?]+))?\/databases\/([^/?]+)\/collections\/([^/?]+)\/(?:query|search|aggregate|vector-search)$/;
const READ_COL_PATH = /^(?:\/projects\/([^/?]+))?\/databases\/([^/?]+)\/collections\/([^/?]+)\/(?:documents|count|search)$/;
const MUT_DOC_PATH = /^(?:\/projects\/([^/?]+))?\/databases\/([^/?]+)\/collections\/([^/?]+)\/documents\/([^/?]+)$/;
const MUT_DOCS_ROOT = /^(?:\/projects\/([^/?]+))?\/databases\/([^/?]+)\/collections\/([^/?]+)\/documents$/;
const MUT_BULK_PATH = /^(?:\/projects\/([^/?]+))?\/databases\/([^/?]+)\/collections\/([^/?]+)\/bulk\/(insert|update|delete)$/;
const MUT_COL_PATH = /^(?:\/projects\/([^/?]+))?\/databases\/([^/?]+)\/collections(?:\/([^/?]+)(?:\/.*)?)?$/;
const MUT_DB_PATH = /^(?:\/projects\/([^/?]+))?\/databases\/([^/?]+)(?:\/.*)?$/;
const MUT_PROJECT_PATH = /^\/projects\/([^/?]+)$/;
const READ_ONLY_POST_PATH = /^(?:(?:\/projects\/[^/?]+)?\/databases\/[^/?]+\/collections\/[^/?]+\/(?:query|search|vector-search|aggregate)|(?:\/projects\/[^/?]+)?\/database-directory\/resolve|\/projects\/invites\/preview)$/;
const AUTH_REVOKE_PATH = /^(?:\/auth\/(?:logout|logout-all|sessions(?:\/.*)?|password|reset-password)|\/oauth\/revoke|(?:\/projects\/[^/?]+)?\/keys\/[^/?]+(?:\/rotate)?)$/;

export function createMemoryReadCacheStorage(maxEntries = DEFAULT_READ_CACHE_MAX_ENTRIES): ReadCacheStorage {
  const limit = Number.isFinite(maxEntries) && maxEntries > 0 ? Math.floor(maxEntries) : DEFAULT_READ_CACHE_MAX_ENTRIES;
  const entries = new Map<string, string>();
  return {
    get(key: string): string | null {
      const value = entries.get(key);
      if (value === undefined) {
        return null;
      }
      entries.delete(key);
      entries.set(key, value);
      return value;
    },
    set(key: string, value: string): void {
      if (entries.has(key)) {
        entries.delete(key);
      } else if (entries.size >= limit * 2) {
        const oldest = entries.keys().next().value;
        if (oldest !== undefined) {
          entries.delete(oldest);
        }
      }
      entries.set(key, value);
    },
    delete(key: string): void {
      entries.delete(key);
    },
    keys(): Iterable<string> {
      return [...entries.keys()];
    },
    clear(): void {
      entries.clear();
    },
  };
}

export function createWebReadCacheStorage(storage?: Storage | null, prefix = ''): ReadCacheStorage {
  const resolveStore = (): Storage | null => {
    if (storage !== undefined) {
      return storage;
    }
    try {
      return typeof globalThis.localStorage !== 'undefined' ? globalThis.localStorage : null;
    } catch {
      return null;
    }
  };
  const qualify = (key: string): string => (prefix === '' ? key : `${prefix}${key}`);
  return {
    get(key: string): string | null {
      const target = resolveStore();
      if (target === null) {
        return null;
      }
      try {
        return target.getItem(qualify(key));
      } catch {
        return null;
      }
    },
    set(key: string, value: string): void {
      const target = resolveStore();
      if (target === null) {
        return;
      }
      try {
        target.setItem(qualify(key), value);
      } catch {
        return;
      }
    },
    delete(key: string): void {
      const target = resolveStore();
      if (target === null) {
        return;
      }
      try {
        target.removeItem(qualify(key));
      } catch {
        return;
      }
    },
    keys(): Iterable<string> {
      const target = resolveStore();
      if (target === null) {
        return [];
      }
      const found: string[] = [];
      try {
        for (let i = 0; i < target.length; i++) {
          const raw = target.key(i);
          if (raw === null) {
            continue;
          }
          if (prefix === '') {
            found.push(raw);
          } else if (raw.startsWith(prefix)) {
            found.push(raw.slice(prefix.length));
          }
        }
      } catch {
        return found;
      }
      return found;
    },
    clear(): void {
      const target = resolveStore();
      if (target === null) {
        return;
      }
      try {
        const toRemove: string[] = [];
        for (let i = 0; i < target.length; i++) {
          const raw = target.key(i);
          if (raw !== null && (prefix === '' ? raw.startsWith(`${READ_CACHE_KEY_ROOT}:`) : raw.startsWith(prefix))) {
            toRemove.push(raw);
          }
        }
        for (const key of toRemove) {
          target.removeItem(key);
        }
      } catch {
        return;
      }
    },
  };
}

function tryBrowserStorage(kind: 'localStorage' | 'sessionStorage'): Storage | null {
  try {
    const candidate = kind === 'localStorage' ? globalThis.localStorage : globalThis.sessionStorage;
    if (candidate === undefined || candidate === null) {
      return null;
    }
    const probe = `${READ_CACHE_KEY_ROOT}:probe`;
    candidate.setItem(probe, '1');
    candidate.removeItem(probe);
    return candidate;
  } catch {
    return null;
  }
}

export function resolveReadCacheStorage(
  option: ReadCacheStorage | ReadCacheStorageKind | undefined,
  maxEntries: number,
): ReadCacheStorage {
  if (option === undefined || option === 'memory') {
    return createMemoryReadCacheStorage(maxEntries);
  }
  if (option === 'localStorage' || option === 'sessionStorage') {
    const web = tryBrowserStorage(option);
    return web !== null ? createWebReadCacheStorage(web) : createMemoryReadCacheStorage(maxEntries);
  }
  return option;
}

function decodeSegment(segment: string): string {
  try {
    return decodeURIComponent(segment);
  } catch {
    return segment;
  }
}

function decodeBase64Url(segment: string): string | null {
  const paddedLength = (4 - (segment.length % 4)) % 4;
  const base64 = segment.replace(/-/g, '+').replace(/_/g, '/') + '='.repeat(paddedLength);
  let binary: string;
  try {
    binary = atob(base64);
  } catch {
    return null;
  }
  const bytes = new Uint8Array(binary.length);
  for (let i = 0; i < binary.length; i++) {
    bytes[i] = binary.charCodeAt(i);
  }
  try {
    return TEXT_DECODER.decode(bytes);
  } catch {
    return null;
  }
}

export function inspectTokenExpiry(
  token: string | null,
  nowMs = Date.now(),
): { readonly expired: boolean; readonly expiresAtMs: number | null } {
  if (token === null || token === '') {
    return { expired: false, expiresAtMs: null };
  }
  const edge = parseEdgeReadToken(token);
  if (edge !== null) {
    const expiresAtMs = edge.expiresAt * 1000;
    return { expired: expiresAtMs <= nowMs, expiresAtMs };
  }
  const firstDot = token.indexOf('.');
  if (firstDot <= 0) {
    return { expired: false, expiresAtMs: null };
  }
  const secondDot = token.indexOf('.', firstDot + 1);
  if (secondDot <= firstDot + 1 || token.indexOf('.', secondDot + 1) >= 0) {
    return { expired: false, expiresAtMs: null };
  }
  const decoded = decodeBase64Url(token.slice(firstDot + 1, secondDot));
  if (decoded === null) {
    return { expired: false, expiresAtMs: null };
  }
  let parsed: unknown;
  try {
    parsed = JSON.parse(decoded) as unknown;
  } catch {
    return { expired: false, expiresAtMs: null };
  }
  if (!isRecord(parsed)) {
    return { expired: false, expiresAtMs: null };
  }
  const exp = parsed['exp'];
  if (typeof exp !== 'number' || !Number.isFinite(exp) || exp <= 0) {
    return { expired: false, expiresAtMs: null };
  }
  const expiresAtMs = exp * 1000;
  return { expired: expiresAtMs <= nowMs, expiresAtMs };
}

export function isCacheablePostPath(path: string): boolean {
  return READ_POST_PATH.test(path);
}

export function isReadOnlyPostPath(path: string): boolean {
  const queryIndex = path.indexOf('?');
  const route = queryIndex >= 0 ? path.slice(0, queryIndex) : path;
  return READ_ONLY_POST_PATH.test(route);
}

export function parseCacheDirectives(headers: Headers, privatePost = false): {
  readonly noStore: boolean;
  readonly maxAgeMs: number | null;
  readonly swrMs: number | null;
  readonly etag: string | null;
  readonly tags: readonly string[];
} {
  const cc = headers.get('cache-control');
  let noStore = false;
  if (cc !== null) {
    for (const part of cc.split(',')) {
      if (part.trim().toLowerCase() === 'no-store') {
        noStore = true;
        break;
      }
    }
  }
  if (privatePost) {
    const age = cc?.match(/^private,\s*max-age=(\d+),\s*must-revalidate$/i);
    return { noStore: !age, maxAgeMs: age ? Math.min(Number(age[1]), 30) * 1000 : 0, swrMs: 0, etag: null, tags: [] };
  }
  let maxAgeMs: number | null = null;
  let swrMs: number | null = null;
  const cdnCc = headers.get('cloudflare-cdn-cache-control');
  if (cdnCc !== null) {
    for (const part of cdnCc.split(',')) {
      const trimmed = part.trim().toLowerCase();
      if (trimmed === 'no-store') {
        noStore = true;
      } else if (trimmed.startsWith('max-age=')) {
        const seconds = Number(trimmed.slice('max-age='.length));
        if (Number.isFinite(seconds) && seconds >= 0) {
          maxAgeMs = seconds * 1000;
        }
      } else if (trimmed.startsWith('stale-while-revalidate=')) {
        const seconds = Number(trimmed.slice('stale-while-revalidate='.length));
        if (Number.isFinite(seconds) && seconds >= 0) {
          swrMs = seconds * 1000;
        }
      }
    }
  }
  const rawEtag = headers.get('etag')?.trim() ?? '';
  const etag = rawEtag === '' ? null : rawEtag;
  const rawTags = headers.get('cache-tag');
  const tags: string[] = [];
  if (rawTags !== null && rawTags !== '') {
    for (const part of rawTags.split(',')) {
      const tag = part.trim();
      if (tag !== '' && tags.length < 64) {
        tags.push(tag);
      }
    }
  }
  return { noStore, maxAgeMs, swrMs, etag, tags };
}

export function parseReadRoute(pathWithQuery: string): ParsedReadRoute | null {
  const queryIndex = pathWithQuery.indexOf('?');
  const route = queryIndex >= 0 ? pathWithQuery.slice(0, queryIndex) : pathWithQuery;
  const query = queryIndex >= 0 ? pathWithQuery.slice(queryIndex + 1) : '';
  const hasRelations = query !== '' && (/(?:^|&)include=[^&]+/.test(query) || query.includes('Relation'));
  const docMatch = READ_DOC_PATH.exec(route);
  if (docMatch !== null) {
    return {
      project: docMatch[1] === undefined ? '' : decodeSegment(docMatch[1]),
      database: decodeSegment(docMatch[2] ?? ''),
      collection: decodeSegment(docMatch[3] ?? ''),
      docId: decodeSegment(docMatch[4] ?? ''),
      hasRelations,
    };
  }
  const post = route.startsWith('POST ');
  const colMatch = post ? READ_POST_PATH.exec(route.slice(5, route.indexOf('#'))) : READ_COL_PATH.exec(route);
  if (colMatch !== null) {
    return {
      project: colMatch[1] === undefined ? '' : decodeSegment(colMatch[1]),
      database: decodeSegment(colMatch[2] ?? ''),
      collection: decodeSegment(colMatch[3] ?? ''),
      docId: null,
      hasRelations: post || hasRelations,
    };
  }
  return null;
}

export function parseMutationTarget(method: string, path: string, jsonBody: unknown): MutationTarget | null {
  const queryIndex = path.indexOf('?');
  const route = queryIndex >= 0 ? path.slice(0, queryIndex) : path;
  if (AUTH_REVOKE_PATH.test(route) || (method === 'DELETE' && route === '/auth/me')) {
    return { kind: 'auth_revoke' };
  }
  const docMatch = MUT_DOC_PATH.exec(route);
  if (docMatch !== null) {
    const project = docMatch[1] === undefined ? '' : decodeSegment(docMatch[1]);
    const database = decodeSegment(docMatch[2] ?? '');
    const collection = decodeSegment(docMatch[3] ?? '');
    const docId = decodeSegment(docMatch[4] ?? '');
    return method === 'DELETE'
      ? { kind: 'doc_delete', project, database, collection, docId }
      : { kind: 'doc_write', project, database, collection, docId };
  }
  const docsRoot = MUT_DOCS_ROOT.exec(route);
  if (docsRoot !== null && method === 'POST') {
    const bodyId = isRecord(jsonBody) && typeof jsonBody['id'] === 'string' && jsonBody['id'] !== '' ? jsonBody['id'] : null;
    return {
      kind: 'col_insert',
      project: docsRoot[1] === undefined ? '' : decodeSegment(docsRoot[1]),
      database: decodeSegment(docsRoot[2] ?? ''),
      collection: decodeSegment(docsRoot[3] ?? ''),
      docId: bodyId,
    };
  }
  const bulkMatch = MUT_BULK_PATH.exec(route);
  if (bulkMatch !== null) {
    const project = bulkMatch[1] === undefined ? '' : decodeSegment(bulkMatch[1]);
    const database = decodeSegment(bulkMatch[2] ?? '');
    const collection = decodeSegment(bulkMatch[3] ?? '');
    const op = bulkMatch[4];
    if (op === 'insert') {
      return { kind: 'col_insert', project, database, collection, docId: null };
    }
    return op === 'delete'
      ? { kind: 'col_delete', project, database, collection }
      : { kind: 'col_write', project, database, collection };
  }
  const colMatch = MUT_COL_PATH.exec(route);
  if (colMatch !== null) {
    return {
      kind: 'db_write',
      project: colMatch[1] === undefined ? '' : decodeSegment(colMatch[1]),
      database: decodeSegment(colMatch[2] ?? ''),
    };
  }
  const dbMatch = MUT_DB_PATH.exec(route);
  if (dbMatch !== null) {
    return {
      kind: 'db_write',
      project: dbMatch[1] === undefined ? '' : decodeSegment(dbMatch[1]),
      database: decodeSegment(dbMatch[2] ?? ''),
    };
  }
  const projectMatch = MUT_PROJECT_PATH.exec(route);
  if (projectMatch !== null && method === 'DELETE') {
    return { kind: 'project_write', project: decodeSegment(projectMatch[1] ?? '') };
  }
  return null;
}

function projectMatches(entryProject: string, targetProject: string): boolean {
  return entryProject === '' || targetProject === '' || entryProject === targetProject;
}

function sanitizeTagSegment(value: string): string {
  if (/^[A-Za-z0-9\-_.]+$/.test(value)) {
    return value;
  }
  const bytes = TEXT_ENCODER.encode(value);
  let out = '';
  for (let i = 0; i < bytes.length; i++) {
    const b = bytes[i] ?? 0;
    const safe =
      (b >= 65 && b <= 90) ||
      (b >= 97 && b <= 122) ||
      (b >= 48 && b <= 57) ||
      b === 45 ||
      b === 95 ||
      b === 46;
    out += safe ? String.fromCharCode(b) : `%${b.toString(16).toUpperCase().padStart(2, '0')}`;
  }
  return out;
}

function hasCollectionTag(tags: readonly string[], prefix: string, project: string, database: string, collection: string): boolean {
  const safeDb = sanitizeTagSegment(database);
  const safeCol = sanitizeTagSegment(collection);
  const suffix = `:${safeDb}:${safeCol}`;
  const exact = project !== '' ? `${prefix}:${sanitizeTagSegment(project)}:${safeDb}:${safeCol}` : null;
  for (const tag of tags) {
    if (exact !== null && tag === exact) {
      return true;
    }
    if (project === '' && tag.startsWith(`${prefix}:`) && tag.endsWith(suffix)) {
      return true;
    }
  }
  return false;
}

function hasDocTag(tags: readonly string[], project: string, database: string, collection: string, docId: string): boolean {
  const safeDb = sanitizeTagSegment(database);
  const safeCol = sanitizeTagSegment(collection);
  const safeId = sanitizeTagSegment(docId);
  const suffix = `:${safeDb}:${safeCol}:${safeId}`;
  const exact = project !== '' ? `doc:${sanitizeTagSegment(project)}:${safeDb}:${safeCol}:${safeId}` : null;
  for (const tag of tags) {
    if (exact !== null && tag === exact) {
      return true;
    }
    if (project === '' && tag.startsWith('doc:') && tag.endsWith(suffix)) {
      return true;
    }
  }
  return false;
}

export function shouldInvalidateCacheItem(item: ScopeIndexItem, target: MutationTarget): boolean {
  switch (target.kind) {
    case 'auth_revoke':
      return true;
    case 'project_write':
      return projectMatches(item.p, target.project);
    case 'db_write':
      return item.db === target.database && projectMatches(item.p, target.project);
    case 'doc_write': {
      if (item.db !== target.database || !projectMatches(item.p, target.project)) {
        return false;
      }
      if (item.col === target.collection && (item.id === null || item.id === target.docId)) {
        return true;
      }
      if (item.tags.length > 0) {
        return (
          hasDocTag(item.tags, target.project, target.database, target.collection, target.docId) ||
          hasCollectionTag(item.tags, 'col', target.project, target.database, target.collection)
        );
      }
      return item.rel;
    }
    case 'col_insert': {
      if (item.db !== target.database || !projectMatches(item.p, target.project)) {
        return false;
      }
      if (item.col === target.collection && (item.id === null || (target.docId !== null && item.id === target.docId))) {
        return true;
      }
      if (item.tags.length > 0) {
        return hasCollectionTag(item.tags, 'col', target.project, target.database, target.collection);
      }
      return item.rel;
    }
    case 'col_write': {
      if (item.db !== target.database || !projectMatches(item.p, target.project)) {
        return false;
      }
      if (item.col === target.collection) {
        return true;
      }
      if (item.tags.length > 0) {
        return (
          hasCollectionTag(item.tags, 'col', target.project, target.database, target.collection) ||
          hasCollectionTag(item.tags, 'docs', target.project, target.database, target.collection)
        );
      }
      return item.rel;
    }
    case 'doc_delete': {
      if (item.db !== target.database || !projectMatches(item.p, target.project)) {
        return false;
      }
      if (item.col === target.collection && (item.id === null || item.id === target.docId)) {
        return true;
      }
      if (item.tags.length > 0) {
        return (
          hasDocTag(item.tags, target.project, target.database, target.collection, target.docId) ||
          hasCollectionTag(item.tags, 'col', target.project, target.database, target.collection) ||
          hasCollectionTag(item.tags, 'del', target.project, target.database, target.collection)
        );
      }
      return true;
    }
    case 'col_delete': {
      if (item.db !== target.database || !projectMatches(item.p, target.project)) {
        return false;
      }
      if (item.col === target.collection) {
        return true;
      }
      if (item.tags.length > 0) {
        return (
          hasCollectionTag(item.tags, 'col', target.project, target.database, target.collection) ||
          hasCollectionTag(item.tags, 'docs', target.project, target.database, target.collection) ||
          hasCollectionTag(item.tags, 'del', target.project, target.database, target.collection)
        );
      }
      return true;
    }
  }
}
