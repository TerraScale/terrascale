import { trimTrailingSlashes } from './http-path.js';

export const REGIONS_HEADER = 'x-terrascale-regions';

export const REGION_HINT_TTL_MS = 5 * 60 * 1000;

export const REGION_HINT_MAX_ENTRIES = 1024;

const REGION_LABEL = /^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$/;

const IPV4_LITERAL = /^\d{1,3}(?:\.\d{1,3}){3}$/;

interface RegionHintEntry {
  readonly origin: string;
  readonly expiresAt: number;
}

export function databaseRouteKey(path: string): string | null {
  const queryIndex = path.indexOf('?');
  const route = queryIndex >= 0 ? path.slice(0, queryIndex) : path;
  const trimmed = route.startsWith('/') ? route.slice(1) : route;
  if (trimmed === '') {
    return null;
  }
  const parts = trimmed.split('/');
  if (parts[0] === 'databases') {
    const db = parts[1];
    return db !== undefined && db !== '' ? `/${decodeSegment(db)}` : null;
  }
  if (parts[0] === 'projects' && parts[2] === 'databases') {
    const project = parts[1];
    const db = parts[3];
    return project !== undefined && project !== '' && db !== undefined && db !== ''
      ? `${decodeSegment(project)}/${decodeSegment(db)}`
      : null;
  }
  return null;
}

export function parseFirstRegion(raw: string | null): string | null {
  if (raw === null || raw === '') {
    return null;
  }
  for (const part of raw.split(',')) {
    const normalized = part.trim().toLowerCase();
    if (normalized !== '' && REGION_LABEL.test(normalized)) {
      return normalized;
    }
  }
  return null;
}

export function resolveRegionalOrigin(
  baseUrl: string,
  region: string,
  regionUrls?: ReadonlyMap<string, string>,
): string | null {
  const normalized = region.trim().toLowerCase();
  if (!REGION_LABEL.test(normalized)) {
    return null;
  }
  const override = regionUrls?.get(normalized);
  if (override !== undefined) {
    return override;
  }
  let parsed: URL;
  try {
    parsed = new URL(baseUrl);
  } catch {
    return null;
  }
  if (parsed.protocol !== 'http:' && parsed.protocol !== 'https:') {
    return null;
  }
  let host = parsed.hostname.toLowerCase();
  if (
    host === '' ||
    host === 'localhost' ||
    host.endsWith('.localhost') ||
    host.startsWith('[') ||
    host.includes(':') ||
    IPV4_LITERAL.test(host) ||
    !host.includes('.')
  ) {
    return null;
  }
  if (host.startsWith('www.') && host.slice(4).includes('.')) {
    host = host.slice(4);
  }
  if (host.startsWith(`${normalized}.`)) {
    return null;
  }
  parsed.hostname = `${normalized}.${host}`;
  return trimTrailingSlashes(parsed.toString());
}

export class RegionHintCache {
  readonly #baseUrl: string;
  readonly #regionUrls: ReadonlyMap<string, string>;
  readonly #entries = new Map<string, RegionHintEntry>();

  constructor(baseUrl: string, regionUrls?: Readonly<Record<string, string>>) {
    this.#baseUrl = trimTrailingSlashes(baseUrl);
    const normalized = new Map<string, string>();
    if (regionUrls !== undefined) {
      for (const [key, value] of Object.entries(regionUrls)) {
        const region = key.trim().toLowerCase();
        const url = value.trim();
        if (region !== '' && REGION_LABEL.test(region) && isHttpUrl(url)) {
          normalized.set(region, trimTrailingSlashes(url));
        }
      }
    }
    this.#regionUrls = normalized;
  }

  get(dbKey: string, now = Date.now()): string | null {
    const entry = this.#entries.get(dbKey);
    if (entry === undefined) {
      return null;
    }
    if (entry.expiresAt > now) {
      return entry.origin;
    }
    this.#entries.delete(dbKey);
    return null;
  }

  observe(dbKey: string, headerValue: string | null, now = Date.now()): void {
    const region = parseFirstRegion(headerValue);
    if (region === null) {
      return;
    }
    const origin = resolveRegionalOrigin(this.#baseUrl, region, this.#regionUrls);
    if (origin === null || origin === this.#baseUrl) {
      return;
    }
    if (!this.#entries.has(dbKey) && this.#entries.size >= REGION_HINT_MAX_ENTRIES) {
      this.#prune(now);
      if (this.#entries.size >= REGION_HINT_MAX_ENTRIES) {
        const oldest = this.#entries.keys().next().value;
        if (oldest !== undefined) {
          this.#entries.delete(oldest);
        }
      }
    }
    this.#entries.delete(dbKey);
    this.#entries.set(dbKey, { origin, expiresAt: now + REGION_HINT_TTL_MS });
  }

  evict(dbKey: string, origin: string): void {
    const current = this.#entries.get(dbKey);
    if (current !== undefined && current.origin === origin) {
      this.#entries.delete(dbKey);
    }
  }

  clear(): void {
    this.#entries.clear();
  }

  #prune(now: number): void {
    for (const [key, entry] of this.#entries) {
      if (entry.expiresAt <= now) {
        this.#entries.delete(key);
      }
    }
  }
}

export function isPinFallbackError(error: { readonly kind: string; readonly status: number | null }): boolean {
  return error.kind === 'network' || error.kind === 'timeout' || (error.kind === 'http' && error.status !== null && error.status >= 500);
}

function decodeSegment(segment: string): string {
  try {
    return decodeURIComponent(segment);
  } catch {
    return segment;
  }
}

function isHttpUrl(raw: string): boolean {
  try {
    const parsed = new URL(raw);
    return parsed.protocol === 'http:' || parsed.protocol === 'https:';
  } catch {
    return false;
  }
}
