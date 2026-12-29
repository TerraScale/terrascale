package terrascale

import (
	"context"
	"crypto/sha256"
	"encoding/hex"
	"net/http"
	"slices"
	"strings"
	"sync"
	"sync/atomic"
	"time"
)

type ReadCacheOptions struct {
	Enabled       bool
	Storage       ReadCacheStorage
	MaxEntries    int
	MaxEntryBytes int
	DefaultTTL    time.Duration
}

type readCacheLookupState uint8

const (
	cacheStateMiss readCacheLookupState = iota
	cacheStateHit
	cacheStateRevalidate
)

type readCacheLookupResult struct {
	state readCacheLookupState
	entry *ReadCacheEntry
	stale bool
}

type readCacheFetchFunc func(ctx context.Context, ifNoneMatch string) (body []byte, status int, headers http.Header, err error)

type readCache struct {
	storage       ReadCacheStorage
	maxEntries    int
	maxEntryBytes int
	defaultTTL    time.Duration
	diag          *readDiagnostics
	writeGen      atomic.Uint64
	authEpoch     atomic.Uint64
	mu            sync.Mutex
	scopeIndex    map[string]map[string]*ReadCacheEntry
	revalidating  map[string]struct{}
	swrWG         sync.WaitGroup
}

func newReadCache(opts *ReadCacheOptions, diag *readDiagnostics) *readCache {
	if opts == nil || !opts.Enabled {
		return nil
	}
	maxEntries := opts.MaxEntries
	if maxEntries <= 0 {
		maxEntries = defaultReadCacheMaxEntries
	}
	maxEntryBytes := opts.MaxEntryBytes
	if maxEntryBytes <= 0 {
		maxEntryBytes = defaultReadCacheMaxEntryBytes
	}
	defaultTTL := opts.DefaultTTL
	if defaultTTL <= 0 {
		defaultTTL = defaultReadCacheTTL
	}
	storage := opts.Storage
	if storage == nil {
		storage = NewMemoryReadCache(maxEntries)
	}
	return &readCache{
		storage:       storage,
		maxEntries:    maxEntries,
		maxEntryBytes: maxEntryBytes,
		defaultTTL:    defaultTTL,
		diag:          diag,
		scopeIndex:    make(map[string]map[string]*ReadCacheEntry),
		revalidating:  make(map[string]struct{}),
	}
}

func sha256Prefix32(input string) string {
	sum := sha256.Sum256([]byte(input))
	return hex.EncodeToString(sum[:16])
}

func canonicalHeaderFingerprint(headers http.Header) string {
	if len(headers) == 0 {
		return ""
	}
	keys := make([]string, 0, len(headers))
	for k := range headers {
		lower := strings.ToLower(k)
		if lower == "accept" {
			continue
		}
		keys = append(keys, k)
	}
	if len(keys) == 0 {
		return ""
	}
	slices.SortFunc(keys, func(a, b string) int {
		return strings.Compare(strings.ToLower(a), strings.ToLower(b))
	})
	var b strings.Builder
	for _, k := range keys {
		b.WriteString(strings.ToLower(k))
		b.WriteByte(':')
		b.WriteString(strings.Join(headers.Values(k), ","))
		b.WriteByte('\n')
	}
	return b.String()
}

func (c *readCache) deriveScopeHash(origin, authKind, credential string, headers http.Header) string {
	if c == nil || authKind == "" || authKind == "none" {
		return ""
	}
	raw := readCacheKeyRoot + "\x00" + origin + "\x00" + authKind + "\x00" + credential + "\x00" + canonicalHeaderFingerprint(headers)
	return sha256Prefix32(raw)
}

func (c *readCache) scopePrefix(scopeHash string) string {
	return readCacheKeyRoot + ":" + scopeHash + ":"
}

func (c *readCache) entryKey(scopeHash, routeURL string, headers http.Header) string {
	material := routeURL
	if fp := canonicalHeaderFingerprint(headers); fp != "" {
		material += "\x00" + fp
	}
	return c.scopePrefix(scopeHash) + "e:" + sha256Prefix32(material)
}

func (c *readCache) currentWriteGen() uint64 {
	if c == nil {
		return 0
	}
	return c.writeGen.Load()
}

func (c *readCache) bumpWriteGen() uint64 {
	if c == nil {
		return 0
	}
	return c.writeGen.Add(1)
}

func (c *readCache) currentAuthEpoch() uint64 {
	if c == nil {
		return 0
	}
	return c.authEpoch.Load()
}

func (c *readCache) bumpAuthEpoch() uint64 {
	if c == nil {
		return 0
	}
	return c.authEpoch.Add(1)
}

func (c *readCache) lookup(ctx context.Context, scopeHash, routeURL string, mode ReadCacheMode, now time.Time) readCacheLookupResult {
	return c.lookupWithHeaders(ctx, scopeHash, routeURL, nil, mode, now)
}

func (c *readCache) lookupWithHeaders(ctx context.Context, scopeHash, routeURL string, headers http.Header, mode ReadCacheMode, now time.Time) readCacheLookupResult {
	if c == nil || scopeHash == "" || mode == ReadCacheReload || mode == ReadCacheNoStore {
		return readCacheLookupResult{state: cacheStateMiss}
	}
	if ctx == nil {
		ctx = context.Background()
	}
	storageKey := c.entryKey(scopeHash, routeURL, headers)
	entry, err := c.storage.Get(ctx, storageKey)
	if err != nil || entry == nil {
		if c.diag != nil {
			c.diag.recordCacheMiss(routeURL)
		}
		return readCacheLookupResult{state: cacheStateMiss}
	}
	mustRevalidate := mode == ReadCacheNoCache
	if !mustRevalidate && entry.ExpiresAt.After(now) {
		if c.diag != nil {
			c.diag.recordCacheHit(routeURL, false, entry.SizeBytes)
		}
		return readCacheLookupResult{state: cacheStateHit, entry: entry, stale: false}
	}
	if !mustRevalidate && entry.StaleUntil.After(now) {
		if c.diag != nil {
			c.diag.recordCacheHit(routeURL, true, entry.SizeBytes)
		}
		return readCacheLookupResult{state: cacheStateHit, entry: entry, stale: true}
	}
	if entry.ETag != "" {
		return readCacheLookupResult{state: cacheStateRevalidate, entry: entry, stale: true}
	}
	c.deleteKey(ctx, scopeHash, storageKey)
	if c.diag != nil {
		c.diag.recordCacheMiss(routeURL)
	}
	return readCacheLookupResult{state: cacheStateMiss}
}

func (c *readCache) computeBounds(d cacheDirectives, maxExpiresAt, now time.Time) (time.Time, time.Time, bool) {
	if d.noStore {
		return time.Time{}, time.Time{}, false
	}
	ttl := c.defaultTTL
	if d.hasSMaxAge {
		ttl = d.sMaxAge
	} else if d.hasMaxAge {
		ttl = d.maxAge
	}
	var expiresAt time.Time
	if d.noCache {
		expiresAt = now
	} else {
		expiresAt = now.Add(ttl)
	}
	staleUntil := expiresAt
	if !d.mustRevalidate && !d.noCache && d.hasSWR {
		staleUntil = expiresAt.Add(d.swr)
	}
	if !maxExpiresAt.IsZero() {
		if maxExpiresAt.Before(expiresAt) {
			expiresAt = maxExpiresAt
		}
		if maxExpiresAt.Before(staleUntil) {
			staleUntil = maxExpiresAt
		}
	}
	if !expiresAt.After(now) && !staleUntil.After(now) && d.etag == "" {
		return time.Time{}, time.Time{}, false
	}
	return expiresAt, staleUntil, true
}

func (c *readCache) store(ctx context.Context, scopeHash, routeURL string, body []byte, headers http.Header, maxExpiresAt time.Time, writeGen, authEpoch uint64, now time.Time) bool {
	return c.storeWithHeaders(ctx, scopeHash, routeURL, nil, body, headers, maxExpiresAt, writeGen, authEpoch, now)
}

func (c *readCache) storeWithHeaders(ctx context.Context, scopeHash, routeURL string, varyHeaders http.Header, body []byte, headers http.Header, maxExpiresAt time.Time, writeGen, authEpoch uint64, now time.Time) bool {
	if c == nil || scopeHash == "" {
		return false
	}
	if authEpoch != c.authEpoch.Load() || writeGen < c.writeGen.Load() {
		return false
	}
	if len(body) > c.maxEntryBytes {
		return false
	}
	d := parseCacheDirectives(headers)
	expiresAt, staleUntil, ok := c.computeBounds(d, maxExpiresAt, now)
	if !ok {
		return false
	}
	parsed, _ := parseReadRoute(routeURL)
	if ctx == nil {
		ctx = context.Background()
	}
	storageKey := c.entryKey(scopeHash, routeURL, varyHeaders)
	entry := &ReadCacheEntry{
		Key:        storageKey,
		Body:       body,
		ETag:       d.etag,
		Tags:       d.tags,
		StoredAt:   now,
		ExpiresAt:  expiresAt,
		StaleUntil: staleUntil,
		Project:    parsed.project,
		Database:   parsed.database,
		Collection: parsed.collection,
		DocID:      parsed.docID,
		HasRel:     parsed.hasRelations,
		SizeBytes:  len(body),
	}
	if authEpoch != c.authEpoch.Load() || writeGen < c.writeGen.Load() {
		return false
	}
	if err := c.storage.Set(ctx, storageKey, entry); err != nil {
		return false
	}
	if authEpoch != c.authEpoch.Load() || writeGen < c.writeGen.Load() {
		_ = c.storage.Delete(ctx, storageKey)
		return false
	}
	c.mu.Lock()
	idx := c.scopeIndex[scopeHash]
	if idx == nil {
		idx = make(map[string]*ReadCacheEntry)
		c.scopeIndex[scopeHash] = idx
	}
	idx[storageKey] = cloneReadCacheEntry(entry)
	c.mu.Unlock()
	if c.diag != nil {
		c.diag.recordCacheWrite(routeURL, len(body))
	}
	return true
}

func (c *readCache) refreshOnNotModified(ctx context.Context, scopeHash, routeURL string, fallback *ReadCacheEntry, headers http.Header, maxExpiresAt time.Time, writeGen, authEpoch uint64, now time.Time) bool {
	if c == nil || scopeHash == "" || fallback == nil {
		return false
	}
	if authEpoch != c.authEpoch.Load() || writeGen < c.writeGen.Load() {
		return false
	}
	if ctx == nil {
		ctx = context.Background()
	}
	d := parseCacheDirectives(headers)
	if d.noStore {
		c.deleteKey(ctx, scopeHash, fallback.Key)
		return false
	}
	if d.etag == "" {
		d.etag = fallback.ETag
	}
	if len(d.tags) == 0 {
		d.tags = fallback.Tags
	}
	expiresAt, staleUntil, ok := c.computeBounds(d, maxExpiresAt, now)
	if !ok {
		c.deleteKey(ctx, scopeHash, fallback.Key)
		return false
	}
	updated := cloneReadCacheEntry(fallback)
	updated.ETag = d.etag
	updated.Tags = slices.Clone(d.tags)
	updated.StoredAt = now
	updated.ExpiresAt = expiresAt
	updated.StaleUntil = staleUntil
	if authEpoch != c.authEpoch.Load() || writeGen < c.writeGen.Load() {
		return false
	}
	if err := c.storage.Set(ctx, updated.Key, updated); err != nil {
		return false
	}
	c.mu.Lock()
	idx := c.scopeIndex[scopeHash]
	if idx == nil {
		idx = make(map[string]*ReadCacheEntry)
		c.scopeIndex[scopeHash] = idx
	}
	idx[updated.Key] = cloneReadCacheEntry(updated)
	c.mu.Unlock()
	if c.diag != nil {
		c.diag.recordCacheRevalidation(routeURL, true, fallback.SizeBytes)
	}
	return true
}

func (c *readCache) revalidateInBackground(scopeHash, routeURL string, entry *ReadCacheEntry, maxExpiresAt time.Time, fetch readCacheFetchFunc) bool {
	if c == nil || scopeHash == "" || entry == nil || fetch == nil {
		return false
	}
	revalKey := scopeHash + "\x00" + routeURL
	c.mu.Lock()
	if _, active := c.revalidating[revalKey]; active {
		c.mu.Unlock()
		return false
	}
	c.revalidating[revalKey] = struct{}{}
	c.mu.Unlock()

	authEpoch := c.authEpoch.Load()
	writeGen := c.writeGen.Load()
	fallback := cloneReadCacheEntry(entry)

	c.swrWG.Add(1)
	go func() {
		defer c.swrWG.Done()
		defer func() {
			c.mu.Lock()
			delete(c.revalidating, revalKey)
			c.mu.Unlock()
		}()
		ctx := context.Background()
		body, status, headers, err := fetch(ctx, fallback.ETag)
		if err != nil {
			return
		}
		if authEpoch != c.authEpoch.Load() || writeGen < c.writeGen.Load() {
			return
		}
		now := time.Now()
		if status == http.StatusNotModified {
			c.refreshOnNotModified(ctx, scopeHash, routeURL, fallback, headers, maxExpiresAt, writeGen, authEpoch, now)
			return
		}
		if status == http.StatusOK {
			c.store(ctx, scopeHash, routeURL, body, headers, maxExpiresAt, writeGen, authEpoch, now)
			if c.diag != nil {
				c.diag.recordCacheRevalidation(routeURL, false, 0)
			}
		}
	}()
	return true
}

func (c *readCache) waitRevalidations() {
	if c == nil {
		return
	}
	c.swrWG.Wait()
}

func (c *readCache) deleteKey(ctx context.Context, scopeHash, storageKey string) {
	_ = c.storage.Delete(ctx, storageKey)
	c.mu.Lock()
	if idx := c.scopeIndex[scopeHash]; idx != nil {
		delete(idx, storageKey)
	}
	c.mu.Unlock()
}

func (c *readCache) deleteRoute(ctx context.Context, scopeHash, routeURL string) {
	if c == nil || scopeHash == "" {
		return
	}
	if ctx == nil {
		ctx = context.Background()
	}
	c.deleteKey(ctx, scopeHash, c.entryKey(scopeHash, routeURL, nil))
}

func (c *readCache) invalidateMutation(ctx context.Context, scopeHash, method, path string, jsonBody []byte) int {
	if c == nil || scopeHash == "" {
		return 0
	}
	if ctx == nil {
		ctx = context.Background()
	}
	c.writeGen.Add(1)
	target, ok := parseMutationTarget(method, path, jsonBody)
	if !ok {
		return 0
	}
	if target.kind == mutAuthRevoke {
		return c.purgeScope(ctx, scopeHash, "revoked")
	}
	c.mu.Lock()
	idx := c.scopeIndex[scopeHash]
	var toDelete []string
	for k, entry := range idx {
		if shouldInvalidateCacheEntry(entry, target) {
			toDelete = append(toDelete, k)
		}
	}
	for _, k := range toDelete {
		delete(idx, k)
	}
	c.mu.Unlock()
	for _, k := range toDelete {
		_ = c.storage.Delete(ctx, k)
	}
	if len(toDelete) > 0 && c.diag != nil {
		c.diag.recordCacheInvalidation(string(target.kind), len(toDelete))
	}
	return len(toDelete)
}

func (c *readCache) purgeScope(ctx context.Context, scopeHash, reason string) int {
	if c == nil || scopeHash == "" {
		return 0
	}
	if ctx == nil {
		ctx = context.Background()
	}
	c.authEpoch.Add(1)
	prefix := c.scopePrefix(scopeHash)
	keySet := make(map[string]struct{})
	c.mu.Lock()
	if idx := c.scopeIndex[scopeHash]; idx != nil {
		for k := range idx {
			keySet[k] = struct{}{}
		}
		delete(c.scopeIndex, scopeHash)
	}
	c.mu.Unlock()
	if keys, err := c.storage.Keys(ctx); err == nil {
		for _, k := range keys {
			if strings.HasPrefix(k, prefix) {
				keySet[k] = struct{}{}
			}
		}
	}
	for k := range keySet {
		_ = c.storage.Delete(ctx, k)
	}
	if c.diag != nil {
		c.diag.recordCacheAuthPurge(reason, len(keySet))
	}
	return len(keySet)
}

func (c *readCache) clear(ctx context.Context) error {
	if c == nil {
		return nil
	}
	if ctx == nil {
		ctx = context.Background()
	}
	c.authEpoch.Add(1)
	c.writeGen.Add(1)
	c.mu.Lock()
	clear(c.scopeIndex)
	c.mu.Unlock()
	return c.storage.Clear(ctx)
}
