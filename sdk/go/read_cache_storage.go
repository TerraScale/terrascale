package terrascale

import (
	"bytes"
	"container/list"
	"context"
	"encoding/base64"
	"encoding/json"
	"net/http"
	"net/url"
	"regexp"
	"slices"
	"strconv"
	"strings"
	"sync"
	"time"
)

type ReadCacheMode string

const (
	ReadCacheDefault ReadCacheMode = "default"
	ReadCacheNoCache ReadCacheMode = "no-cache"
	ReadCacheNoStore ReadCacheMode = "no-store"
	ReadCacheReload  ReadCacheMode = "reload"
)

const (
	defaultReadCacheTTL           = 30 * time.Second
	defaultReadCacheMaxEntries    = 500
	defaultReadCacheMaxEntryBytes = 262_144
	readCacheKeyRoot              = "ts:rc:v1"
	maxCacheTags                  = 64
)

type ReadCacheEntry struct {
	Key        string
	Body       []byte
	ETag       string
	Tags       []string
	StoredAt   time.Time
	ExpiresAt  time.Time
	StaleUntil time.Time
	Project    string
	Database   string
	Collection string
	DocID      string
	HasRel     bool
	SizeBytes  int
}

type ReadCacheStorage interface {
	Get(ctx context.Context, key string) (*ReadCacheEntry, error)
	Set(ctx context.Context, key string, entry *ReadCacheEntry) error
	Delete(ctx context.Context, key string) error
	Keys(ctx context.Context) ([]string, error)
	Clear(ctx context.Context) error
}

type memoryCacheItem struct {
	key   string
	entry *ReadCacheEntry
}

type MemoryReadCache struct {
	mu         sync.Mutex
	maxEntries int
	entries    map[string]*list.Element
	order      *list.List
}

func NewMemoryReadCache(maxEntries int) *MemoryReadCache {
	if maxEntries <= 0 {
		maxEntries = defaultReadCacheMaxEntries
	}
	return &MemoryReadCache{
		maxEntries: maxEntries,
		entries:    make(map[string]*list.Element),
		order:      list.New(),
	}
}

func cloneReadCacheEntry(entry *ReadCacheEntry) *ReadCacheEntry {
	if entry == nil {
		return nil
	}
	cp := *entry
	cp.Body = bytes.Clone(entry.Body)
	cp.Tags = slices.Clone(entry.Tags)
	return &cp
}

func (m *MemoryReadCache) Get(_ context.Context, key string) (*ReadCacheEntry, error) {
	m.mu.Lock()
	defer m.mu.Unlock()
	elem, ok := m.entries[key]
	if !ok {
		return nil, nil
	}
	m.order.MoveToFront(elem)
	item := elem.Value.(*memoryCacheItem)
	return cloneReadCacheEntry(item.entry), nil
}

func (m *MemoryReadCache) Set(_ context.Context, key string, entry *ReadCacheEntry) error {
	if entry == nil {
		return nil
	}
	stored := cloneReadCacheEntry(entry)
	m.mu.Lock()
	defer m.mu.Unlock()
	if elem, ok := m.entries[key]; ok {
		item := elem.Value.(*memoryCacheItem)
		item.entry = stored
		m.order.MoveToFront(elem)
		return nil
	}
	elem := m.order.PushFront(&memoryCacheItem{key: key, entry: stored})
	m.entries[key] = elem
	for m.order.Len() > m.maxEntries {
		back := m.order.Back()
		if back == nil {
			break
		}
		m.order.Remove(back)
		item := back.Value.(*memoryCacheItem)
		delete(m.entries, item.key)
	}
	return nil
}

func (m *MemoryReadCache) Delete(_ context.Context, key string) error {
	m.mu.Lock()
	defer m.mu.Unlock()
	if elem, ok := m.entries[key]; ok {
		m.order.Remove(elem)
		delete(m.entries, key)
	}
	return nil
}

func (m *MemoryReadCache) Keys(_ context.Context) ([]string, error) {
	m.mu.Lock()
	defer m.mu.Unlock()
	keys := make([]string, 0, m.order.Len())
	for elem := m.order.Front(); elem != nil; elem = elem.Next() {
		item := elem.Value.(*memoryCacheItem)
		keys = append(keys, item.key)
	}
	return keys, nil
}

func (m *MemoryReadCache) Clear(_ context.Context) error {
	m.mu.Lock()
	defer m.mu.Unlock()
	m.order.Init()
	clear(m.entries)
	return nil
}

type cacheDirectives struct {
	noStore        bool
	noCache        bool
	mustRevalidate bool
	hasMaxAge      bool
	maxAge         time.Duration
	hasSMaxAge     bool
	sMaxAge        time.Duration
	hasSWR         bool
	swr            time.Duration
	etag           string
	tags           []string
}

func applyCacheControlHeader(raw string, d *cacheDirectives) {
	if raw == "" {
		return
	}
	var (
		hasMaxAge  bool
		maxAge     time.Duration
		hasSMaxAge bool
		sMaxAge    time.Duration
		hasSWR     bool
		swr        time.Duration
	)
	for _, part := range strings.Split(raw, ",") {
		trimmed := strings.ToLower(strings.TrimSpace(part))
		switch {
		case trimmed == "no-store":
			d.noStore = true
		case trimmed == "no-cache":
			d.noCache = true
		case trimmed == "must-revalidate":
			d.mustRevalidate = true
		case strings.HasPrefix(trimmed, "max-age="):
			if sec, err := strconv.ParseFloat(strings.TrimPrefix(trimmed, "max-age="), 64); err == nil && sec >= 0 {
				hasMaxAge = true
				maxAge = time.Duration(sec * float64(time.Second))
			}
		case strings.HasPrefix(trimmed, "s-maxage="):
			if sec, err := strconv.ParseFloat(strings.TrimPrefix(trimmed, "s-maxage="), 64); err == nil && sec >= 0 {
				hasSMaxAge = true
				sMaxAge = time.Duration(sec * float64(time.Second))
			}
		case strings.HasPrefix(trimmed, "stale-while-revalidate="):
			if sec, err := strconv.ParseFloat(strings.TrimPrefix(trimmed, "stale-while-revalidate="), 64); err == nil && sec >= 0 {
				hasSWR = true
				swr = time.Duration(sec * float64(time.Second))
			}
		}
	}
	if hasMaxAge {
		d.hasMaxAge = true
		d.maxAge = maxAge
	}
	if hasSMaxAge {
		d.hasSMaxAge = true
		d.sMaxAge = sMaxAge
	}
	if hasSWR {
		d.hasSWR = true
		d.swr = swr
	}
}

func parseCacheDirectives(headers http.Header) cacheDirectives {
	var d cacheDirectives
	if headers == nil {
		return d
	}
	applyCacheControlHeader(strings.Join(headers.Values("Cache-Control"), ","), &d)
	applyCacheControlHeader(strings.Join(headers.Values("Cloudflare-CDN-Cache-Control"), ","), &d)
	d.etag = strings.TrimSpace(headers.Get("ETag"))
	rawTags := headers.Values("Cache-Tag")
	if len(rawTags) > 0 {
		tags := make([]string, 0, len(rawTags))
		for _, headerVal := range rawTags {
			for _, part := range strings.Split(headerVal, ",") {
				tag := strings.TrimSpace(part)
				if tag != "" && len(tags) < maxCacheTags {
					tags = append(tags, tag)
				}
			}
		}
		if len(tags) > 0 {
			d.tags = tags
		}
	}
	return d
}

var (
	reReadDocPath    = regexp.MustCompile(`^(?:/projects/([^/?]+))?/databases/([^/?]+)/collections/([^/?]+)/documents/([^/?]+)$`)
	reReadColPath    = regexp.MustCompile(`^(?:/projects/([^/?]+))?/databases/([^/?]+)/collections/([^/?]+)/(?:documents|count|search)$`)
	reMutDocsRoot    = regexp.MustCompile(`^(?:/projects/([^/?]+))?/databases/([^/?]+)/collections/([^/?]+)/documents$`)
	reMutBulkPath    = regexp.MustCompile(`^(?:/projects/([^/?]+))?/databases/([^/?]+)/collections/([^/?]+)/bulk/(insert|update|delete)$`)
	reMutColPath     = regexp.MustCompile(`^(?:/projects/([^/?]+))?/databases/([^/?]+)/collections(?:/([^/?]+)(?:/.*)?)?$`)
	reMutDBPath      = regexp.MustCompile(`^(?:/projects/([^/?]+))?/databases/([^/?]+)(?:/.*)?$`)
	reMutProjectPath = regexp.MustCompile(`^/projects/([^/?]+)$`)
	reReadOnlyPost   = regexp.MustCompile(`^(?:(?:/projects/[^/?]+)?/databases/[^/?]+/collections/[^/?]+/(?:query|search|vector-search|aggregate)|(?:/projects/[^/?]+)?/database-directory/resolve|/projects/invites/preview)$`)
	reAuthRevokePath = regexp.MustCompile(`^(?:/auth/(?:logout|logout-all|sessions(?:/.*)?|password|reset-password)|/oauth/revoke|(?:/projects/[^/?]+)?/keys/[^/?]+(?:/rotate)?)$`)
	reIncludeQuery   = regexp.MustCompile(`(?:^|&)include=[^&]+`)
)

type parsedReadRoute struct {
	project      string
	database     string
	collection   string
	docID        string
	hasRelations bool
}

type mutationTargetKind string

const (
	mutDocWrite     mutationTargetKind = "doc_write"
	mutDocDelete    mutationTargetKind = "doc_delete"
	mutColInsert    mutationTargetKind = "col_insert"
	mutColWrite     mutationTargetKind = "col_write"
	mutColDelete    mutationTargetKind = "col_delete"
	mutDBWrite      mutationTargetKind = "db_write"
	mutProjectWrite mutationTargetKind = "project_write"
	mutAuthRevoke   mutationTargetKind = "auth_revoke"
)

type mutationTarget struct {
	kind       mutationTargetKind
	project    string
	database   string
	collection string
	docID      string
}

func decodePathSegment(seg string) string {
	decoded, err := url.PathUnescape(seg)
	if err != nil {
		return seg
	}
	return decoded
}

func splitPathQuery(pathWithQuery string) (string, string) {
	if idx := strings.IndexByte(pathWithQuery, '?'); idx >= 0 {
		return pathWithQuery[:idx], pathWithQuery[idx+1:]
	}
	return pathWithQuery, ""
}

func isReadOnlyPostPath(path string) bool {
	route, _ := splitPathQuery(path)
	return reReadOnlyPost.MatchString(route)
}

func parseReadRoute(pathWithQuery string) (parsedReadRoute, bool) {
	route, query := splitPathQuery(pathWithQuery)
	hasRel := query != "" && (reIncludeQuery.MatchString(query) || strings.Contains(query, "Relation"))
	if m := reReadDocPath.FindStringSubmatch(route); m != nil {
		return parsedReadRoute{
			project:      decodePathSegment(m[1]),
			database:     decodePathSegment(m[2]),
			collection:   decodePathSegment(m[3]),
			docID:        decodePathSegment(m[4]),
			hasRelations: hasRel,
		}, true
	}
	if m := reReadColPath.FindStringSubmatch(route); m != nil {
		return parsedReadRoute{
			project:      decodePathSegment(m[1]),
			database:     decodePathSegment(m[2]),
			collection:   decodePathSegment(m[3]),
			hasRelations: hasRel,
		}, true
	}
	return parsedReadRoute{}, false
}

func parseMutationTarget(method, path string, jsonBody []byte) (mutationTarget, bool) {
	route, _ := splitPathQuery(path)
	upperMethod := strings.ToUpper(method)
	if reAuthRevokePath.MatchString(route) || (upperMethod == http.MethodDelete && route == "/auth/me") {
		return mutationTarget{kind: mutAuthRevoke}, true
	}
	if m := reReadDocPath.FindStringSubmatch(route); m != nil {
		kind := mutDocWrite
		if upperMethod == http.MethodDelete {
			kind = mutDocDelete
		}
		return mutationTarget{
			kind:       kind,
			project:    decodePathSegment(m[1]),
			database:   decodePathSegment(m[2]),
			collection: decodePathSegment(m[3]),
			docID:      decodePathSegment(m[4]),
		}, true
	}
	if m := reMutDocsRoot.FindStringSubmatch(route); m != nil && upperMethod == http.MethodPost {
		var bodyID string
		if len(jsonBody) > 0 {
			var parsed struct {
				ID string `json:"id"`
			}
			if json.Unmarshal(jsonBody, &parsed) == nil {
				bodyID = parsed.ID
			}
		}
		return mutationTarget{
			kind:       mutColInsert,
			project:    decodePathSegment(m[1]),
			database:   decodePathSegment(m[2]),
			collection: decodePathSegment(m[3]),
			docID:      bodyID,
		}, true
	}
	if m := reMutBulkPath.FindStringSubmatch(route); m != nil {
		kind := mutColWrite
		switch m[4] {
		case "insert":
			kind = mutColInsert
		case "delete":
			kind = mutColDelete
		}
		return mutationTarget{
			kind:       kind,
			project:    decodePathSegment(m[1]),
			database:   decodePathSegment(m[2]),
			collection: decodePathSegment(m[3]),
		}, true
	}
	if m := reMutColPath.FindStringSubmatch(route); m != nil {
		return mutationTarget{
			kind:     mutDBWrite,
			project:  decodePathSegment(m[1]),
			database: decodePathSegment(m[2]),
		}, true
	}
	if m := reMutDBPath.FindStringSubmatch(route); m != nil {
		return mutationTarget{
			kind:     mutDBWrite,
			project:  decodePathSegment(m[1]),
			database: decodePathSegment(m[2]),
		}, true
	}
	if m := reMutProjectPath.FindStringSubmatch(route); m != nil && upperMethod == http.MethodDelete {
		return mutationTarget{
			kind:    mutProjectWrite,
			project: decodePathSegment(m[1]),
		}, true
	}
	return mutationTarget{}, false
}

func cacheProjectMatches(entryProject, targetProject string) bool {
	return entryProject == "" || targetProject == "" || entryProject == targetProject
}

func sanitizeCacheTagSegment(value string) string {
	var b strings.Builder
	b.Grow(len(value))
	for i := 0; i < len(value); i++ {
		c := value[i]
		safe := (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-' || c == '_' || c == '.'
		if safe {
			b.WriteByte(c)
		} else {
			const hex = "0123456789ABCDEF"
			b.WriteByte('%')
			b.WriteByte(hex[c>>4])
			b.WriteByte(hex[c&0x0f])
		}
	}
	return b.String()
}

func hasCollectionCacheTag(tags []string, prefix, project, database, collection string) bool {
	safeDB := sanitizeCacheTagSegment(database)
	safeCol := sanitizeCacheTagSegment(collection)
	suffix := ":" + safeDB + ":" + safeCol
	var exact string
	if project != "" {
		exact = prefix + ":" + sanitizeCacheTagSegment(project) + suffix
	}
	for _, tag := range tags {
		if exact != "" && tag == exact {
			return true
		}
		if project == "" && strings.HasPrefix(tag, prefix+":") && strings.HasSuffix(tag, suffix) {
			return true
		}
	}
	return false
}

func hasDocCacheTag(tags []string, project, database, collection, docID string) bool {
	safeDB := sanitizeCacheTagSegment(database)
	safeCol := sanitizeCacheTagSegment(collection)
	safeID := sanitizeCacheTagSegment(docID)
	suffix := ":" + safeDB + ":" + safeCol + ":" + safeID
	var exact string
	if project != "" {
		exact = "doc:" + sanitizeCacheTagSegment(project) + suffix
	}
	for _, tag := range tags {
		if exact != "" && tag == exact {
			return true
		}
		if project == "" && strings.HasPrefix(tag, "doc:") && strings.HasSuffix(tag, suffix) {
			return true
		}
	}
	return false
}

func shouldInvalidateCacheEntry(entry *ReadCacheEntry, target mutationTarget) bool {
	switch target.kind {
	case mutAuthRevoke:
		return true
	case mutProjectWrite:
		return cacheProjectMatches(entry.Project, target.project)
	case mutDBWrite:
		return entry.Database == target.database && cacheProjectMatches(entry.Project, target.project)
	case mutDocWrite:
		if entry.Database != target.database || !cacheProjectMatches(entry.Project, target.project) {
			return false
		}
		if entry.Collection == target.collection && (entry.DocID == "" || entry.DocID == target.docID) {
			return true
		}
		if len(entry.Tags) > 0 {
			return hasDocCacheTag(entry.Tags, target.project, target.database, target.collection, target.docID) ||
				hasCollectionCacheTag(entry.Tags, "col", target.project, target.database, target.collection)
		}
		return entry.HasRel
	case mutColInsert:
		if entry.Database != target.database || !cacheProjectMatches(entry.Project, target.project) {
			return false
		}
		if entry.Collection == target.collection && (entry.DocID == "" || (target.docID != "" && entry.DocID == target.docID)) {
			return true
		}
		if len(entry.Tags) > 0 {
			return hasCollectionCacheTag(entry.Tags, "col", target.project, target.database, target.collection)
		}
		return entry.HasRel
	case mutColWrite:
		if entry.Database != target.database || !cacheProjectMatches(entry.Project, target.project) {
			return false
		}
		if entry.Collection == target.collection {
			return true
		}
		if len(entry.Tags) > 0 {
			return hasCollectionCacheTag(entry.Tags, "col", target.project, target.database, target.collection) ||
				hasCollectionCacheTag(entry.Tags, "docs", target.project, target.database, target.collection)
		}
		return entry.HasRel
	case mutDocDelete:
		if entry.Database != target.database || !cacheProjectMatches(entry.Project, target.project) {
			return false
		}
		if entry.Collection == target.collection && (entry.DocID == "" || entry.DocID == target.docID) {
			return true
		}
		if len(entry.Tags) > 0 {
			return hasDocCacheTag(entry.Tags, target.project, target.database, target.collection, target.docID) ||
				hasCollectionCacheTag(entry.Tags, "col", target.project, target.database, target.collection) ||
				hasCollectionCacheTag(entry.Tags, "del", target.project, target.database, target.collection)
		}
		return true
	case mutColDelete:
		if entry.Database != target.database || !cacheProjectMatches(entry.Project, target.project) {
			return false
		}
		if entry.Collection == target.collection {
			return true
		}
		if len(entry.Tags) > 0 {
			return hasCollectionCacheTag(entry.Tags, "col", target.project, target.database, target.collection) ||
				hasCollectionCacheTag(entry.Tags, "docs", target.project, target.database, target.collection) ||
				hasCollectionCacheTag(entry.Tags, "del", target.project, target.database, target.collection)
		}
		return true
	}
	return false
}

func inspectTokenExpiry(token string, now time.Time) (bool, time.Time, bool) {
	if token == "" {
		return false, time.Time{}, false
	}
	if _, claims, ok := parseReadToken(token); ok {
		expTime := time.Unix(claims.Exp, 0)
		return !expTime.After(now), expTime, true
	}
	firstDot := strings.IndexByte(token, '.')
	if firstDot <= 0 {
		return false, time.Time{}, false
	}
	rest := token[firstDot+1:]
	secondDot := strings.IndexByte(rest, '.')
	if secondDot <= 0 || strings.IndexByte(rest[secondDot+1:], '.') >= 0 {
		return false, time.Time{}, false
	}
	payloadBytes, err := base64.RawURLEncoding.DecodeString(rest[:secondDot])
	if err != nil {
		return false, time.Time{}, false
	}
	var payload struct {
		Exp float64 `json:"exp"`
	}
	if err := json.Unmarshal(payloadBytes, &payload); err != nil || payload.Exp <= 0 {
		return false, time.Time{}, false
	}
	expTime := time.Unix(int64(payload.Exp), 0)
	return !expTime.After(now), expTime, true
}
