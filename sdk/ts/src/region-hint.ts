import { trimTrailingSlashes } from './http-path.js';

export const REGIONS_HEADER = 'x-terrascale-regions';

export const REGION_HINT_TTL_MS = 5 * 60 * 1000;

export const REGION_HINT_MAX_ENTRIES = 1024;

const REGION_FAILURE_COOLDOWN_MS = 60_000;

const REGION_LABEL = /^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$/;

const IPV4_LITERAL = /^\d{1,3}(?:\.\d{1,3}){3}$/;

interface RegionHintEntry {
  readonly origin: string;
  readonly expiresAt: number;
  readonly failed?: boolean;
}

export function databaseRouteKey(path: string): string | null {
  let end = path.indexOf('?');
  if (end < 0) {
    end = path.length;
  }
  const start = path.charCodeAt(0) === 47 ? 1 : 0;
  if (start >= end) {
    return null;
  }
  if (path.startsWith('databases/', start)) {
    const dbStart = start + 10;
    let dbEnd = path.indexOf('/', dbStart);
    if (dbEnd < 0 || dbEnd > end) {
      dbEnd = end;
    }
    if (dbEnd <= dbStart) {
      return null;
    }
    const db = path.slice(dbStart, dbEnd);
    return `/${db.indexOf('%') === -1 ? db : decodeSegment(db)}`;
  }
  if (path.startsWith('projects/', start)) {
    const projectStart = start + 9;
    const projectEnd = path.indexOf('/', projectStart);
    if (projectEnd <= projectStart || projectEnd >= end || !path.startsWith('/databases/', projectEnd)) {
      return null;
    }
    const dbStart = projectEnd + 11;
    let dbEnd = path.indexOf('/', dbStart);
    if (dbEnd < 0 || dbEnd > end) {
      dbEnd = end;
    }
    if (dbEnd <= dbStart) {
      return null;
    }
    const project = path.slice(projectStart, projectEnd);
    const db = path.slice(dbStart, dbEnd);
    return `${project.indexOf('%') === -1 ? project : decodeSegment(project)}/${db.indexOf('%') === -1 ? db : decodeSegment(db)}`;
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
  readonly canPin: boolean;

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
    this.canPin = normalized.size > 0 || resolveRegionalOrigin(this.#baseUrl, 'a', normalized) !== null;
  }

  get(dbKey: string, now?: number): string | null {
    if (this.#entries.size === 0) {
      return null;
    }
    const entry = this.#entries.get(dbKey);
    if (entry === undefined) {
      return null;
    }
    if (entry.expiresAt > (now ?? Date.now())) {
      return entry.failed ? null : entry.origin;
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
    const current = this.#entries.get(dbKey);
    if (current?.failed && current.origin === origin && current.expiresAt > now) {
      return;
    }
    if (!current && this.#entries.size >= REGION_HINT_MAX_ENTRIES) {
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

  markFailed(dbKey: string, origin: string): void {
    const current = this.#entries.get(dbKey);
    if (current !== undefined && current.origin === origin) {
      this.#entries.set(dbKey, { origin, failed: true, expiresAt: Date.now() + REGION_FAILURE_COOLDOWN_MS });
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
