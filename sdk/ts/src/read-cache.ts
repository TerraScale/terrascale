import type { ReadDiagnostics } from './diagnostics.js';
import { isRecord } from './http-errors.js';
import {
  DEFAULT_READ_CACHE_MAX_ENTRIES,
  DEFAULT_READ_CACHE_MAX_ENTRY_BYTES,
  DEFAULT_READ_CACHE_NAMESPACE,
  DEFAULT_READ_CACHE_TTL_MS,
  parseCacheDirectives,
  parseMutationTarget,
  parseReadRoute,
  READ_CACHE_KEY_ROOT,
  resolveReadCacheStorage,
  shouldInvalidateCacheItem,
  type ReadCacheStorage,
  type ReadCacheStorageKind,
  type ScopeIndexItem,
} from './read-cache-storage.js';
import { sha256Hex } from './sha256.js';

export {
  createMemoryReadCacheStorage,
  createWebReadCacheStorage,
  DEFAULT_READ_CACHE_MAX_ENTRIES,
  DEFAULT_READ_CACHE_MAX_ENTRY_BYTES,
  DEFAULT_READ_CACHE_NAMESPACE,
  DEFAULT_READ_CACHE_TTL_MS,
  inspectTokenExpiry,
  isReadOnlyPostPath,
  parseCacheDirectives,
  type ReadCacheStorage,
  type ReadCacheStorageKind,
} from './read-cache-storage.js';

export type ReadCacheMode = 'default' | 'no-cache' | 'no-store' | 'reload';

export interface ReadCacheOptions {
  readonly enabled?: boolean | undefined;
  readonly storage?: ReadCacheStorage | ReadCacheStorageKind | undefined;
  readonly namespace?: string | undefined;
  readonly scopeKey?: string | undefined;
  readonly ttlMs?: number | undefined;
  readonly staleWhileRevalidateMs?: number | undefined;
  readonly maxEntries?: number | undefined;
  readonly maxEntryBytes?: number | undefined;
  readonly revalidateOnHit?: boolean | undefined;
}

export interface ReadCacheScopeInput {
  readonly origin: string;
  readonly authKind: 'apikey' | 'token' | 'header' | 'none';
  readonly credential: string;
  readonly defaultHeaders: Readonly<Record<string, string>>;
}

export interface ReadCacheEntryMeta {
  readonly cacheable: boolean;
  readonly expiresAt: number;
  readonly staleUntil: number;
  readonly tags: readonly string[];
  readonly scopeHash: string;
  readonly writeGeneration: number;
  readonly sessionRevision?: number;
  readonly batch?: BatchSource;
}

interface BatchSource {
  readonly routeKey: string;
  readonly fields: Readonly<Record<string, unknown>>;
  readonly count: number;
}

interface BatchPart {
  readonly routeKey: string;
  readonly item: ScopeIndexItem;
}

interface CachedBatch extends BatchSource {
  readonly scopeHash: string;
  readonly parts: readonly BatchPart[];
  readonly expiresAt: number;
}

export type ReadCacheLookupResult<T> =
  | { readonly state: 'miss' }
  | { readonly state: 'hit'; readonly data: T; readonly stale: boolean; readonly etag: string | null; readonly sizeBytes: number; readonly routeKey: string }
  | { readonly state: 'revalidate'; readonly data: T; readonly etag: string; readonly sizeBytes: number; readonly routeKey: string };

const CACHE_SCHEMA_VERSION = 1;
const TEXT_ENCODER = new TextEncoder();

interface StoredCachePayload {
  readonly v: number;
  readonly scope: string;
  readonly url: string;
  readonly etag: string | null;
  readonly storedAt: number;
  readonly expiresAt: number;
  readonly staleUntil: number;
  readonly project: string;
  readonly database: string;
  readonly collection: string;
  readonly docId: string | null;
  readonly hasRelations: boolean;
  readonly tags: readonly string[];
  readonly sizeBytes: number;
  readonly data: unknown;
}

function isValidPayload(value: unknown, expectedScope: string, expectedUrl: string): value is StoredCachePayload {
  if (!isRecord(value)) {
    return false;
  }
  return (
    value['v'] === CACHE_SCHEMA_VERSION &&
    value['scope'] === expectedScope &&
    value['url'] === expectedUrl &&
    (value['etag'] === null || typeof value['etag'] === 'string') &&
    typeof value['storedAt'] === 'number' &&
    typeof value['expiresAt'] === 'number' &&
    typeof value['staleUntil'] === 'number' &&
    typeof value['project'] === 'string' &&
    typeof value['database'] === 'string' &&
    typeof value['collection'] === 'string' &&
    (value['docId'] === null || typeof value['docId'] === 'string') &&
    typeof value['hasRelations'] === 'boolean' &&
    Array.isArray(value['tags']) &&
    typeof value['sizeBytes'] === 'number' &&
    'data' in value
  );
}

function canonicalHeaderFingerprint(headers: Readonly<Record<string, string>>): string {
  const keys = Object.keys(headers).sort();
  if (keys.length === 0) {
    return '';
  }
  let out = '';
  for (const key of keys) {
    if (key === 'accept') {
      continue;
    }
    out += `${key}:${headers[key] ?? ''}\n`;
  }
  return out;
}

export class ReadCache {
  readonly #storage: ReadCacheStorage;
  readonly #persistIndex: boolean;
  readonly #namespaceHash: string;
  readonly #scopeKey: string;
  readonly #ttlMs: number;
  readonly #swrMs: number;
  readonly #maxEntries: number;
  readonly #maxEntryBytes: number;
  readonly #revalidateOnHit: boolean;
  readonly #diagnostics: ReadDiagnostics;
  readonly #scopeHashes = new Map<string, string>();
  readonly #loadedIndexes = new Map<string, Map<string, ScopeIndexItem>>();
  readonly #loadingIndexes = new Map<string, Promise<Map<string, ScopeIndexItem>>>();
  readonly #revalidating = new Set<string>();
  #lastBatch: CachedBatch | null = null;

  constructor(options: ReadCacheOptions, diagnostics: ReadDiagnostics) {
    const maxEntries =
      options.maxEntries !== undefined && Number.isFinite(options.maxEntries) && options.maxEntries > 0
        ? Math.floor(options.maxEntries)
        : DEFAULT_READ_CACHE_MAX_ENTRIES;
    const maxEntryBytes =
      options.maxEntryBytes !== undefined && Number.isFinite(options.maxEntryBytes) && options.maxEntryBytes > 0
        ? Math.floor(options.maxEntryBytes)
        : DEFAULT_READ_CACHE_MAX_ENTRY_BYTES;
    const ttlMs =
      options.ttlMs !== undefined && Number.isFinite(options.ttlMs) && options.ttlMs >= 0
        ? Math.floor(options.ttlMs)
        : DEFAULT_READ_CACHE_TTL_MS;
    const swrMs =
      options.staleWhileRevalidateMs !== undefined && Number.isFinite(options.staleWhileRevalidateMs) && options.staleWhileRevalidateMs > 0
        ? Math.floor(options.staleWhileRevalidateMs)
        : 0;
    const namespace = options.namespace !== undefined && options.namespace !== '' ? options.namespace : DEFAULT_READ_CACHE_NAMESPACE;
    this.#storage = resolveReadCacheStorage(options.storage, maxEntries);
    this.#persistIndex = options.storage !== undefined && options.storage !== 'memory';
    this.#namespaceHash = sha256Hex(namespace).slice(0, 12);
    this.#scopeKey = options.scopeKey ?? '';
    this.#ttlMs = ttlMs;
    this.#swrMs = swrMs;
    this.#maxEntries = maxEntries;
    this.#maxEntryBytes = maxEntryBytes;
    this.#revalidateOnHit = options.revalidateOnHit === true;
    this.#diagnostics = diagnostics;
  }

  deriveScopeHash(input: ReadCacheScopeInput): string | null {
    if (input.authKind === 'none' && this.#scopeKey === '') {
      return null;
    }
    const headerFingerprint = canonicalHeaderFingerprint(input.defaultHeaders);
    const cacheKey = `${input.origin}\0${input.authKind}\0${input.credential}\0${headerFingerprint}`;
    const existing = this.#scopeHashes.get(cacheKey);
    if (existing !== undefined) {
      return existing;
    }
    const raw = `${READ_CACHE_KEY_ROOT}\0${input.origin}\0${this.#namespaceHash}\0${this.#scopeKey}\0${input.authKind}\0${input.credential}\0${headerFingerprint}`;
    const digest = sha256Hex(raw).slice(0, 32);
    if (this.#scopeHashes.size >= 32) {
      this.#scopeHashes.clear();
    }
    this.#scopeHashes.set(cacheKey, digest);
    return digest;
  }

  lookup<T>(scopeHash: string, routeKey: string, mode: ReadCacheMode, now = Date.now()): Promise<ReadCacheLookupResult<T>> {
    if (mode === 'reload' || mode === 'no-store') {
      return Promise.resolve({ state: 'miss' });
    }
    const batch = this.#lastBatch;
    if (batch !== null && batch.scopeHash === scopeHash && batch.routeKey === routeKey && mode === 'default' && !this.#revalidateOnHit) {
      return this.#lookupBatch<T>(batch, now);
    }
    return this.#lookupEntry<T>(scopeHash, routeKey, this.#entryKey(scopeHash, routeKey), mode, now);
  }

  async #lookupBatch<T>(batch: CachedBatch, now: number): Promise<ReadCacheLookupResult<T>> {
    const { scopeHash, routeKey, parts } = batch;
    const index = this.#loadedIndexes.get(scopeHash);
    const intact = () => this.#lastBatch === batch && index !== undefined && parts.every(({ item }) => index.get(item.k) === item);
    if (batch.expiresAt > now && intact()) {
      const hits = await Promise.all(parts.map(part => this.#lookupEntry(scopeHash, part.routeKey, part.item.k, 'default', now)));
      const items: unknown[] = [];
      let sizeBytes = 0;
      for (const hit of hits) {
        if (hit.state !== 'hit' || hit.stale) break;
        items.push(hit.data);
        sizeBytes += hit.sizeBytes;
      }
      if (items.length === batch.count && intact()) {
        return { state: 'hit', data: { ...batch.fields, items } as T, stale: false, etag: null, sizeBytes, routeKey };
      }
    }
    if (this.#lastBatch === batch) this.#lastBatch = null;
    return { state: 'miss' };
  }

  async #lookupEntry<T>(scopeHash: string, routeKey: string, storageKey: string, mode: ReadCacheMode, now: number): Promise<ReadCacheLookupResult<T>> {
    const raw = await this.#safeGet(storageKey);
    if (raw === null) {
      return { state: 'miss' };
    }
    let parsed: unknown;
    try {
      parsed = JSON.parse(raw) as unknown;
    } catch {
      await this.#removeEntry(scopeHash, storageKey);
      return { state: 'miss' };
    }
    if (!isValidPayload(parsed, scopeHash, routeKey)) {
      await this.#removeEntry(scopeHash, storageKey);
      return { state: 'miss' };
    }
    const mustRevalidate = mode === 'no-cache' || this.#revalidateOnHit;
    if (!mustRevalidate && parsed.expiresAt > now) {
      return { state: 'hit', data: parsed.data as T, stale: false, etag: parsed.etag, sizeBytes: parsed.sizeBytes, routeKey };
    }
    if (!mustRevalidate && parsed.staleUntil > now) {
      return { state: 'hit', data: parsed.data as T, stale: true, etag: parsed.etag, sizeBytes: parsed.sizeBytes, routeKey };
    }
    if (parsed.etag !== null) {
      return { state: 'revalidate', data: parsed.data as T, etag: parsed.etag, sizeBytes: parsed.sizeBytes, routeKey };
    }
    await this.#removeEntry(scopeHash, storageKey);
    return { state: 'miss' };
  }

  async storeResponse(
    scopeHash: string,
    routeKey: string,
    data: unknown,
    headers: Headers,
    maxExpiresAtMs: number | null,
    writeGeneration: number,
    now = Date.now(),
    sessionRevision?: number,
    isStale?: () => boolean,
  ): Promise<ReadCacheEntryMeta | null> {
    const directives = parseCacheDirectives(headers, routeKey.startsWith('POST '));
    if (directives.noStore) {
      if (!isStale?.() && (this.#persistIndex || this.#loadedIndexes.has(scopeHash))) {
        await this.deleteRoute(scopeHash, routeKey);
      }
      return null;
    }
    const effectiveTtlMs = directives.maxAgeMs === null ? this.#ttlMs : Math.min(this.#ttlMs, directives.maxAgeMs);
    const effectiveSwrMs = directives.swrMs === null ? this.#swrMs : Math.min(this.#swrMs, directives.swrMs);
    let expiresAt = now + effectiveTtlMs;
    let staleUntil = expiresAt + effectiveSwrMs;
    if (maxExpiresAtMs !== null) {
      expiresAt = Math.min(expiresAt, maxExpiresAtMs);
      staleUntil = Math.min(staleUntil, maxExpiresAtMs);
    }
    if (expiresAt <= now && staleUntil <= now && directives.etag === null) {
      return null;
    }
    const result = await this.#writeEntry(scopeHash, routeKey, data, directives.etag, directives.tags, expiresAt, staleUntil, now, isStale);
    if (result === 'skipped' || isStale?.()) {
      return null;
    }
    const slots = this.#maxEntries - (result === 'stored' ? 1 : 0);
    if (!isRecord(data) || !Array.isArray(data['items']) || data['items'].length > slots) return null;
    const meta: ReadCacheEntryMeta = {
      cacheable: true, expiresAt, staleUntil, tags: directives.tags, scopeHash, writeGeneration,
      ...(sessionRevision === undefined ? {} : { sessionRevision }),
    };
    if (result === 'oversized' && !this.#persistIndex && data['items'].length === data['limit'] && data['offset'] === 0) {
      const { items, ...fields } = data;
      if (items.length > 0) return { ...meta, batch: { routeKey, fields, count: items.length } };
    }
    return meta;
  }

  async storeDecomposedDocument(
    scopeHash: string,
    routeKey: string,
    data: unknown,
    meta: ReadCacheEntryMeta,
    now = Date.now(),
    isStale?: () => boolean,
  ): Promise<void> {
    if (!meta.cacheable || (meta.expiresAt <= now && meta.staleUntil <= now) || isStale?.() === true) {
      return;
    }
    await this.storeDecomposedDocuments(scopeHash, [{ routeKey, data }], meta, now, isStale);
  }

  async storeDecomposedDocuments(
    scopeHash: string,
    entries: readonly { readonly routeKey: string; readonly data: unknown }[],
    meta: ReadCacheEntryMeta,
    now = Date.now(),
    isStale?: () => boolean,
  ): Promise<void> {
    if (!meta.cacheable || entries.length === 0 || (meta.expiresAt <= now && meta.staleUntil <= now) || isStale?.() === true) {
      return;
    }
    const index = await this.#loadIndex(scopeHash);
    if (isStale?.() === true) {
      return;
    }
    let dirty = false;
    const parts: BatchPart[] | undefined = meta.batch === undefined ? undefined : [];
    for (let i = 0; i < entries.length; i++) {
      if (isStale?.() === true) {
        break;
      }
      const entry = entries[i] as { readonly routeKey: string; readonly data: unknown };
      const prepared = this.#prepareEntry(
        scopeHash,
        entry.routeKey,
        entry.data,
        null,
        meta.tags,
        meta.expiresAt,
        meta.staleUntil,
        now,
      );
      if (prepared === null || prepared === 'oversized') {
        continue;
      }
      if (!index.has(prepared.storageKey) && index.size >= this.#maxEntries) {
        await this.#evictOldest(scopeHash, index, now, false);
        if (isStale?.() === true) {
          break;
        }
      }
      const written = await this.#safeSet(prepared.storageKey, prepared.serialized);
      if (!written) {
        continue;
      }
      if (isStale?.() === true) {
        await this.#safeDelete(prepared.storageKey);
        break;
      }
      index.delete(prepared.storageKey);
      index.set(prepared.storageKey, prepared.item);
      parts?.push({ routeKey: entry.routeKey, item: prepared.item });
      dirty = true;
      this.#diagnostics.recordCacheWrite(entry.routeKey, prepared.sizeBytes);
    }
    if (dirty && isStale?.() !== true) {
      if (meta.batch && parts?.length === meta.batch.count) {
        this.#lastBatch = { ...meta.batch, scopeHash, parts, expiresAt: meta.expiresAt };
      }
      await this.#saveIndex(scopeHash, index);
    }
  }

  async refreshOnNotModified(
    scopeHash: string,
    routeKey: string,
    data: unknown,
    fallbackEtag: string,
    headers: Headers,
    maxExpiresAtMs: number | null,
    now = Date.now(),
    isStale?: () => boolean,
  ): Promise<void> {
    const directives = parseCacheDirectives(headers);
    if (directives.noStore) {
      await this.#removeEntry(scopeHash, this.#entryKey(scopeHash, routeKey));
      return;
    }
    const effectiveTtlMs = directives.maxAgeMs === null ? this.#ttlMs : Math.min(this.#ttlMs, directives.maxAgeMs);
    const effectiveSwrMs = directives.swrMs === null ? this.#swrMs : Math.min(this.#swrMs, directives.swrMs);
    let expiresAt = now + effectiveTtlMs;
    let staleUntil = expiresAt + effectiveSwrMs;
    if (maxExpiresAtMs !== null) {
      expiresAt = Math.min(expiresAt, maxExpiresAtMs);
      staleUntil = Math.min(staleUntil, maxExpiresAtMs);
    }
    await this.#writeEntry(scopeHash, routeKey, data, directives.etag ?? fallbackEtag, directives.tags, expiresAt, staleUntil, now, isStale);
  }

  async deleteRoute(scopeHash: string, routeKey: string): Promise<void> {
    if (this.#lastBatch?.scopeHash === scopeHash && this.#lastBatch.routeKey === routeKey) this.#lastBatch = null;
    await this.#removeEntry(scopeHash, this.#entryKey(scopeHash, routeKey));
  }

  async invalidateMutation(scopeHash: string, method: string, path: string, jsonBody: unknown): Promise<number> {
    const target = parseMutationTarget(method, path, jsonBody);
    if (target === null) {
      return 0;
    }
    if (target.kind === 'auth_revoke') {
      return this.purgeScope(scopeHash, 'revoked');
    }
    const index = await this.#loadIndex(scopeHash);
    const toDelete: string[] = [];
    for (const [key, item] of index) {
      if (shouldInvalidateCacheItem(item, target)) {
        toDelete.push(key);
      }
    }
    if (toDelete.length === 0) {
      return 0;
    }
    for (const key of toDelete) {
      index.delete(key);
      await this.#safeDelete(key);
    }
    await this.#saveIndex(scopeHash, index);
    this.#diagnostics.recordCacheInvalidation(target.kind, toDelete.length);
    return toDelete.length;
  }

  async purgeScope(scopeHash: string, reason: 'revoked' | 'logout' | 'manual'): Promise<number> {
    if (this.#lastBatch?.scopeHash === scopeHash) this.#lastBatch = null;
    const prefix = this.#scopePrefix(scopeHash);
    const index = await this.#loadIndex(scopeHash);
    const keys = new Set<string>(index.keys());
    if (typeof this.#storage.keys === 'function') {
      try {
        const all = await this.#storage.keys();
        for (const key of all) {
          if (key.startsWith(prefix)) {
            keys.add(key);
          }
        }
      } catch {
      }
    }
    let removed = 0;
    for (const key of keys) {
      await this.#safeDelete(key);
      if (key !== this.#indexKey(scopeHash)) {
        removed++;
      }
    }
    await this.#safeDelete(this.#indexKey(scopeHash));
    this.#loadingIndexes.delete(scopeHash);
    this.#loadedIndexes.delete(scopeHash);
    this.#diagnostics.recordCacheAuthPurge(reason, removed);
    return removed;
  }

  tryStartRevalidation(scopeHash: string, routeKey: string): boolean {
    const key = `${scopeHash}:${routeKey}`;
    if (this.#revalidating.has(key)) {
      return false;
    }
    this.#revalidating.add(key);
    return true;
  }

  finishRevalidation(scopeHash: string, routeKey: string): void {
    this.#revalidating.delete(`${scopeHash}:${routeKey}`);
  }

  #prepareEntry(
    scopeHash: string,
    routeKey: string,
    data: unknown,
    etag: string | null,
    tags: readonly string[],
    expiresAt: number,
    staleUntil: number,
    now: number,
  ): { readonly storageKey: string; readonly serialized: string; readonly sizeBytes: number; readonly item: ScopeIndexItem } | 'oversized' | null {
    const parsed = parseReadRoute(routeKey);
    if (parsed === null) {
      return null;
    }
    let serializedData: string;
    try {
      serializedData = JSON.stringify(data);
    } catch {
      return null;
    }
    if (typeof serializedData !== 'string') return null;
    if (serializedData.length > this.#maxEntryBytes) return 'oversized';
    const sizeBytes = TEXT_ENCODER.encode(serializedData).byteLength;
    if (sizeBytes > this.#maxEntryBytes) {
      return 'oversized';
    }
    const payload: StoredCachePayload = {
      v: CACHE_SCHEMA_VERSION,
      scope: scopeHash,
      url: routeKey,
      etag,
      storedAt: now,
      expiresAt,
      staleUntil,
      project: parsed.project,
      database: parsed.database,
      collection: parsed.collection,
      docId: parsed.docId,
      hasRelations: parsed.hasRelations,
      tags,
      sizeBytes,
      data,
    };
    let serialized: string;
    try {
      serialized = JSON.stringify(payload);
    } catch {
      return null;
    }
    const limit = this.#maxEntryBytes + 2048;
    if (serialized.length * 3 > limit && TEXT_ENCODER.encode(serialized).byteLength > limit) {
      return 'oversized';
    }
    const storageKey = this.#entryKey(scopeHash, routeKey);
    return {
      storageKey,
      serialized,
      sizeBytes,
      item: {
        k: storageKey,
        p: parsed.project,
        db: parsed.database,
        col: parsed.collection,
        id: parsed.docId,
        rel: parsed.hasRelations,
        tags,
        exp: expiresAt,
        swr: staleUntil,
        at: now,
      },
    };
  }

  async #writeEntry(
    scopeHash: string,
    routeKey: string,
    data: unknown,
    etag: string | null,
    tags: readonly string[],
    expiresAt: number,
    staleUntil: number,
    now: number,
    isStale?: () => boolean,
  ): Promise<'stored' | 'oversized' | 'skipped'> {
    if (this.#lastBatch?.scopeHash === scopeHash && this.#lastBatch.routeKey === routeKey) this.#lastBatch = null;
    const prepared = this.#prepareEntry(scopeHash, routeKey, data, etag, tags, expiresAt, staleUntil, now);
    if (prepared === null || isStale?.()) return 'skipped';
    if (prepared === 'oversized') {
      await this.#removeEntry(scopeHash, this.#entryKey(scopeHash, routeKey));
      return 'oversized';
    }
    const index = await this.#loadIndex(scopeHash);
    if (isStale?.()) return 'skipped';
    if (!index.has(prepared.storageKey) && index.size >= this.#maxEntries) {
      await this.#evictOldest(scopeHash, index, now, true);
      if (isStale?.()) return 'skipped';
    }
    const written = await this.#safeSet(prepared.storageKey, prepared.serialized);
    if (!written) {
      return 'skipped';
    }
    if (isStale?.()) {
      await this.#safeDelete(prepared.storageKey);
      return 'skipped';
    }
    index.delete(prepared.storageKey);
    index.set(prepared.storageKey, prepared.item);
    await this.#saveIndex(scopeHash, index);
    this.#diagnostics.recordCacheWrite(routeKey, prepared.sizeBytes);
    return 'stored';
  }

  async #evictOldest(scopeHash: string, index: Map<string, ScopeIndexItem>, now: number, save: boolean): Promise<void> {
    for (const [key, item] of index) {
      if (item.exp <= now && item.swr <= now) {
        index.delete(key);
        await this.#safeDelete(key);
      }
    }
    while (index.size >= this.#maxEntries) {
      const oldest = index.keys().next().value;
      if (oldest === undefined) {
        break;
      }
      index.delete(oldest);
      await this.#safeDelete(oldest);
    }
    if (save) {
      await this.#saveIndex(scopeHash, index);
    }
  }

  async #removeEntry(scopeHash: string, storageKey: string): Promise<void> {
    await this.#safeDelete(storageKey);
    const index = await this.#loadIndex(scopeHash);
    if (index.delete(storageKey)) {
      await this.#saveIndex(scopeHash, index);
    }
  }

  #loadIndex(scopeHash: string): Promise<Map<string, ScopeIndexItem>> {
    const cached = this.#loadedIndexes.get(scopeHash);
    if (cached !== undefined) {
      return Promise.resolve(cached);
    }
    const pending = this.#loadingIndexes.get(scopeHash);
    if (pending !== undefined) {
      return pending;
    }
    const load = this.#readIndexFromStorage(scopeHash).then((map) => {
      if (this.#loadingIndexes.get(scopeHash) === load) {
        this.#loadingIndexes.delete(scopeHash);
        this.#loadedIndexes.set(scopeHash, map);
      }
      return map;
    });
    this.#loadingIndexes.set(scopeHash, load);
    return load;
  }

  async #readIndexFromStorage(scopeHash: string): Promise<Map<string, ScopeIndexItem>> {
    const map = new Map<string, ScopeIndexItem>();
    const raw = await this.#safeGet(this.#indexKey(scopeHash));
    if (raw !== null) {
      try {
        const parsed = JSON.parse(raw) as unknown;
        if (Array.isArray(parsed)) {
          for (const entry of parsed) {
            if (
              isRecord(entry) &&
              typeof entry['k'] === 'string' &&
              typeof entry['p'] === 'string' &&
              typeof entry['db'] === 'string' &&
              typeof entry['col'] === 'string' &&
              (entry['id'] === null || typeof entry['id'] === 'string') &&
              typeof entry['rel'] === 'boolean' &&
              Array.isArray(entry['tags']) &&
              typeof entry['exp'] === 'number' &&
              typeof entry['swr'] === 'number' &&
              typeof entry['at'] === 'number'
            ) {
              map.set(entry['k'], entry as unknown as ScopeIndexItem);
            }
          }
        }
      } catch {
      }
    }
    return map;
  }

  async #saveIndex(scopeHash: string, index: Map<string, ScopeIndexItem>): Promise<void> {
    if (!this.#persistIndex) return;
    try {
      await this.#safeSet(this.#indexKey(scopeHash), JSON.stringify([...index.values()]));
    } catch {
      return;
    }
  }

  #scopePrefix(scopeHash: string): string {
    return `${READ_CACHE_KEY_ROOT}:${this.#namespaceHash}:${scopeHash}:`;
  }

  #indexKey(scopeHash: string): string {
    return `${this.#scopePrefix(scopeHash)}idx`;
  }

  #entryKey(scopeHash: string, routeKey: string): string {
    return `${this.#scopePrefix(scopeHash)}e:${sha256Hex(routeKey).slice(0, 32)}`;
  }

  async #safeGet(key: string): Promise<string | null> {
    try {
      const value = await this.#storage.get(key);
      return typeof value === 'string' ? value : null;
    } catch {
      return null;
    }
  }

  async #safeSet(key: string, value: string): Promise<boolean> {
    try {
      await this.#storage.set(key, value);
      return true;
    } catch {
      return false;
    }
  }

  async #safeDelete(key: string): Promise<void> {
    try {
      await this.#storage.delete(key);
    } catch {
      return;
    }
  }
}

export function createReadCache(
  option: boolean | ReadCacheOptions | undefined,
  diagnostics: ReadDiagnostics,
): ReadCache | null {
  if (option === undefined || option === false) {
    return null;
  }
  if (option === true) {
    return new ReadCache({}, diagnostics);
  }
  if (option.enabled === false) {
    return null;
  }
  return new ReadCache(option, diagnostics);
}
