import { isRecord } from './http-errors.js';
import { trimTrailingSlashes } from './http-path.js';

export const READ_TOKEN_HEADER = 'x-terrascale-read-token';

export const EDGE_READ_TOKEN_REFRESH_MARGIN_SECONDS = 30;

const FILES_HOST = 'files.terrascale.tech';

const TEXT_DECODER = new TextDecoder();

interface CachedReadToken {
  readonly projectId: string;
  readonly token: string;
  readonly expiresAt: number;
}

interface ParsedReadToken {
  readonly projectId: string;
  readonly expiresAt: number;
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
  for (let index = 0; index < binary.length; index++) {
    bytes[index] = binary.charCodeAt(index);
  }
  try {
    return TEXT_DECODER.decode(bytes);
  } catch {
    return null;
  }
}

export function parseEdgeReadToken(raw: string | null): ParsedReadToken | null {
  if (raw === null || raw === '' || raw.includes('\r') || raw.includes('\n')) {
    return null;
  }
  const firstDot = raw.indexOf('.');
  if (firstDot <= 0) {
    return null;
  }
  const secondDot = raw.indexOf('.', firstDot + 1);
  if (secondDot <= firstDot + 1 || secondDot === raw.length - 1 || raw.indexOf('.', secondDot + 1) >= 0) {
    return null;
  }
  if (raw.slice(0, firstDot) !== 'v0') {
    return null;
  }
  const decoded = decodeBase64Url(raw.slice(firstDot + 1, secondDot));
  if (decoded === null) {
    return null;
  }
  let parsed: unknown;
  try {
    parsed = JSON.parse(decoded) as unknown;
  } catch {
    return null;
  }
  if (!isRecord(parsed)) {
    return null;
  }
  const projectId = parsed['p'];
  const scope = parsed['s'];
  const exp = parsed['exp'];
  if (typeof projectId !== 'string' || projectId === '' || scope !== 'read' || typeof exp !== 'number' || !Number.isSafeInteger(exp) || exp <= 0) {
    return null;
  }
  return { projectId, expiresAt: exp };
}

export class ReadTokenCache {
  readonly #entries = new Map<string, CachedReadToken>();
  #owner: string | null = null;

  get(projectKey: string, owner: string | null, nowSeconds?: number): CachedReadToken | null {
    if (this.#entries.size === 0 || this.#owner !== owner) {
      return null;
    }
    const entry = this.#entries.get(projectKey);
    if (entry === undefined) {
      return null;
    }
    const now = nowSeconds ?? Date.now() / 1000;
    if (entry.expiresAt > now + EDGE_READ_TOKEN_REFRESH_MARGIN_SECONDS) {
      return entry;
    }
    this.#entries.delete(projectKey);
    return null;
  }

  observe(raw: string | null, inferredProject: boolean, owner: string | null, nowSeconds = Date.now() / 1000): void {
    const parsed = parseEdgeReadToken(raw);
    if (parsed === null || raw === null || parsed.expiresAt <= nowSeconds + EDGE_READ_TOKEN_REFRESH_MARGIN_SECONDS) {
      return;
    }
    const entry: CachedReadToken = { token: raw, projectId: parsed.projectId, expiresAt: parsed.expiresAt };
    if (this.#owner !== owner) {
      this.#entries.clear();
      this.#owner = owner;
    }
    this.#put(parsed.projectId, entry);
    if (inferredProject) {
      this.#put('', entry);
    }
  }

  evict(projectKey: string, token: string): void {
    const current = this.#entries.get(projectKey);
    if (current?.token === token) {
      this.#entries.delete(projectKey);
    }
    if (projectKey === '') {
      for (const [key, entry] of this.#entries) {
        if (entry.token === token) {
          this.#entries.delete(key);
        }
      }
      return;
    }
    if (this.#entries.get('')?.token === token) {
      this.#entries.delete('');
    }
  }

  clear(): void {
    this.#entries.clear();
  }

  #put(key: string, entry: CachedReadToken): void {
    const existing = this.#entries.get(key);
    if (existing === undefined || entry.expiresAt >= existing.expiresAt) {
      this.#entries.set(key, entry);
    }
  }
}

export function eligibleReadProjectKey(method: string, path: string): string | null {
  if (method !== 'GET') {
    return null;
  }
  let end = path.indexOf('?');
  if (end < 0) {
    end = path.length;
  }
  let pos = 0;
  let projectSegment: string | undefined;
  if (path.startsWith('/projects/')) {
    const pEnd = path.indexOf('/', 10);
    if (pEnd <= 10 || pEnd >= end) {
      return null;
    }
    projectSegment = path.slice(10, pEnd);
    pos = pEnd;
  }
  if (!path.startsWith('/databases/', pos)) {
    return null;
  }
  const dbStart = pos + 11;
  const dbEnd = path.indexOf('/', dbStart);
  if (dbEnd <= dbStart || dbEnd >= end || path.startsWith('tsdb_', dbStart) || !path.startsWith('/collections/', dbEnd)) {
    return null;
  }
  const colStart = dbEnd + 13;
  const colEnd = path.indexOf('/', colStart);
  if (colEnd <= colStart || colEnd >= end) {
    return null;
  }
  const tailStart = colEnd + 1;
  const tailLen = end - tailStart;
  const eligible =
    (tailLen === 9 && path.startsWith('documents', tailStart)) ||
    (tailLen === 5 && path.startsWith('count', tailStart)) ||
    (tailLen === 6 && path.startsWith('search', tailStart)) ||
    (tailLen > 10 &&
      path.startsWith('documents/', tailStart) &&
      (path.indexOf('/', tailStart + 10) < 0 || path.indexOf('/', tailStart + 10) >= end));
  if (!eligible) {
    return null;
  }
  if (projectSegment === undefined) {
    return '';
  }
  if (projectSegment.indexOf('%') === -1) {
    return projectSegment;
  }
  try {
    return decodeURIComponent(projectSegment);
  } catch {
    return projectSegment;
  }
}

export function isInferredProjectPath(path: string): boolean {
  return path.startsWith('/databases/');
}

export function resolveFilesBaseUrl(baseUrl: string, filesUrl: string | null | undefined): string {
  if (filesUrl !== undefined && filesUrl !== null && filesUrl !== '') {
    return trimTrailingSlashes(filesUrl);
  }
  try {
    const parsed = new URL(baseUrl);
    const host = parsed.hostname.toLowerCase();
    if (host === 'terrascale.tech' || host === 'www.terrascale.tech') {
      parsed.hostname = FILES_HOST;
      return trimTrailingSlashes(parsed.toString());
    }
  } catch {
    return trimTrailingSlashes(baseUrl);
  }
  return trimTrailingSlashes(baseUrl);
}
