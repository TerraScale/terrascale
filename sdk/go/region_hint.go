package terrascale

import (
	"container/list"
	"net"
	"net/http"
	"net/url"
	"strings"
	"sync"
	"sync/atomic"
	"time"
)

const (
	HeaderRegions        = "X-TerraScale-Regions"
	regionHintTTL        = 5 * time.Minute
	regionHintCooldown   = 60 * time.Second
	regionHintMaxEntries = 1024
)

var canonRegions = http.CanonicalHeaderKey(HeaderRegions)

type regionHintEntry struct {
	key       string
	origin    string
	expiresAt time.Time
	elem      *list.Element
}

type regionCooldownKey struct {
	dbKey  string
	origin string
}

type regionHintCache struct {
	baseRoot   string
	regionURLs map[string]string
	nonEmpty   atomic.Bool
	mu         sync.Mutex
	entries    map[string]*regionHintEntry
	cooldowns  map[regionCooldownKey]time.Time
	order      *list.List
}

func newRegionHintCache(baseRoot string, regionURLs map[string]string) *regionHintCache {
	normalized := make(map[string]string, len(regionURLs))
	for k, v := range regionURLs {
		region, ok := normalizeRegionLabel(k)
		if !ok {
			continue
		}
		trimmed := strings.TrimSpace(v)
		parsed, err := url.Parse(trimmed)
		if err != nil || (parsed.Scheme != "http" && parsed.Scheme != "https") || parsed.Host == "" {
			continue
		}
		normalized[region] = trimTrailingSlashes(trimmed)
	}
	return &regionHintCache{
		baseRoot:   trimTrailingSlashes(baseRoot),
		regionURLs: normalized,
		order:      list.New(),
	}
}

func (c *regionHintCache) empty() bool {
	return c == nil || !c.nonEmpty.Load()
}

func (c *regionHintCache) get(dbKey string, now time.Time) string {
	if c == nil || dbKey == "" || !c.nonEmpty.Load() {
		return ""
	}
	c.mu.Lock()
	defer c.mu.Unlock()
	if c.entries == nil {
		return ""
	}
	entry := c.entries[dbKey]
	if entry == nil {
		return ""
	}
	if entry.expiresAt.After(now) {
		if c.inCooldownLocked(dbKey, entry.origin, now) {
			delete(c.entries, dbKey)
			c.order.Remove(entry.elem)
			if len(c.entries) == 0 {
				c.nonEmpty.Store(false)
			}
			return ""
		}
		return entry.origin
	}
	delete(c.entries, dbKey)
	c.order.Remove(entry.elem)
	if len(c.entries) == 0 {
		c.nonEmpty.Store(false)
	}
	return ""
}

func (c *regionHintCache) inCooldownLocked(dbKey, origin string, now time.Time) bool {
	if c.cooldowns == nil {
		return false
	}
	k := regionCooldownKey{dbKey: dbKey, origin: origin}
	until, ok := c.cooldowns[k]
	if !ok {
		return false
	}
	if until.After(now) {
		return true
	}
	delete(c.cooldowns, k)
	return false
}

func (c *regionHintCache) observe(dbKey, rawHeader string, now time.Time) {
	if c == nil || dbKey == "" || rawHeader == "" {
		return
	}
	region, ok := parseFirstRegion(rawHeader)
	if !ok {
		return
	}
	origin := resolveRegionalOrigin(c.baseRoot, region, c.regionURLs)
	if origin == "" || origin == c.baseRoot {
		return
	}
	c.mu.Lock()
	defer c.mu.Unlock()
	if c.inCooldownLocked(dbKey, origin, now) {
		return
	}
	if c.entries == nil {
		c.entries = make(map[string]*regionHintEntry, 8)
	}
	expiresAt := now.Add(regionHintTTL)
	if existing := c.entries[dbKey]; existing != nil {
		existing.origin = origin
		existing.expiresAt = expiresAt
		c.order.MoveToBack(existing.elem)
		c.nonEmpty.Store(true)
		return
	}
	if len(c.entries) >= regionHintMaxEntries {
		c.pruneLocked(now)
		for len(c.entries) >= regionHintMaxEntries {
			front := c.order.Front()
			if front == nil {
				break
			}
			evicted := front.Value.(*regionHintEntry)
			c.order.Remove(front)
			delete(c.entries, evicted.key)
		}
	}
	entry := &regionHintEntry{key: dbKey, origin: origin, expiresAt: expiresAt}
	entry.elem = c.order.PushBack(entry)
	c.entries[dbKey] = entry
	c.nonEmpty.Store(true)
}

func (c *regionHintCache) evict(dbKey, origin string) {
	if c == nil || dbKey == "" || origin == "" {
		return
	}
	c.mu.Lock()
	defer c.mu.Unlock()
	c.evictLocked(dbKey, origin)
}

func (c *regionHintCache) evictLocked(dbKey, origin string) {
	if c.entries == nil {
		return
	}
	if existing := c.entries[dbKey]; existing != nil && existing.origin == origin {
		delete(c.entries, dbKey)
		c.order.Remove(existing.elem)
		if len(c.entries) == 0 {
			c.nonEmpty.Store(false)
		}
	}
}

func (c *regionHintCache) markFailed(dbKey, origin string, now time.Time) {
	if c == nil || dbKey == "" || origin == "" {
		return
	}
	c.mu.Lock()
	defer c.mu.Unlock()
	c.evictLocked(dbKey, origin)
	if c.cooldowns == nil {
		c.cooldowns = make(map[regionCooldownKey]time.Time, 8)
	} else if len(c.cooldowns) >= regionHintMaxEntries {
		for k, until := range c.cooldowns {
			if !until.After(now) {
				delete(c.cooldowns, k)
			}
		}
		if len(c.cooldowns) >= regionHintMaxEntries {
			clear(c.cooldowns)
		}
	}
	c.cooldowns[regionCooldownKey{dbKey: dbKey, origin: origin}] = now.Add(regionHintCooldown)
}

func (c *regionHintCache) pruneLocked(now time.Time) {
	for el := c.order.Front(); el != nil; {
		next := el.Next()
		entry := el.Value.(*regionHintEntry)
		if !entry.expiresAt.After(now) {
			c.order.Remove(el)
			delete(c.entries, entry.key)
		}
		el = next
	}
	if len(c.entries) == 0 {
		c.nonEmpty.Store(false)
	}
}

func databaseRouteKey(path string) string {
	route := path
	if idx := strings.IndexByte(route, '?'); idx >= 0 {
		route = route[:idx]
	}
	route = strings.TrimPrefix(route, "/")
	if route == "" {
		return ""
	}
	first, rest, hasRest := strings.Cut(route, "/")
	if !hasRest {
		return ""
	}
	if first == "databases" {
		db, _, _ := strings.Cut(rest, "/")
		if db == "" {
			return ""
		}
		return "/" + unescapeSegment(db)
	}
	if first == "projects" {
		proj, afterProj, ok := strings.Cut(rest, "/")
		if !ok || proj == "" {
			return ""
		}
		kind, afterKind, ok := strings.Cut(afterProj, "/")
		if !ok || kind != "databases" {
			return ""
		}
		db, _, _ := strings.Cut(afterKind, "/")
		if db == "" {
			return ""
		}
		return unescapeSegment(proj) + "/" + unescapeSegment(db)
	}
	return ""
}

func parseFirstRegion(raw string) (string, bool) {
	for _, part := range strings.Split(raw, ",") {
		if region, ok := normalizeRegionLabel(part); ok {
			return region, true
		}
	}
	return "", false
}

func resolveRegionalOrigin(baseRoot, region string, regionURLs map[string]string) string {
	normalized, ok := normalizeRegionLabel(region)
	if !ok {
		return ""
	}
	if override, exists := regionURLs[normalized]; exists {
		return override
	}
	parsed, err := url.Parse(baseRoot)
	if err != nil || (parsed.Scheme != "http" && parsed.Scheme != "https") {
		return ""
	}
	host := strings.ToLower(parsed.Hostname())
	if host == "" || host == "localhost" || strings.HasSuffix(host, ".localhost") || !strings.Contains(host, ".") || net.ParseIP(host) != nil {
		return ""
	}
	if strings.HasPrefix(host, "www.") && strings.Contains(host[4:], ".") {
		host = host[4:]
	}
	if strings.HasPrefix(host, normalized+".") {
		return ""
	}
	newHost := normalized + "." + host
	if port := parsed.Port(); port != "" {
		parsed.Host = net.JoinHostPort(newHost, port)
	} else {
		parsed.Host = newHost
	}
	return trimTrailingSlashes(parsed.String())
}

func normalizeRegionLabel(raw string) (string, bool) {
	trimmed := strings.ToLower(strings.TrimSpace(raw))
	if len(trimmed) < 1 || len(trimmed) > 63 || trimmed[0] == '-' || trimmed[len(trimmed)-1] == '-' {
		return "", false
	}
	for i := 0; i < len(trimmed); i++ {
		ch := trimmed[i]
		if !((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch == '-') {
			return "", false
		}
	}
	return trimmed, true
}

func unescapeSegment(seg string) string {
	if !strings.Contains(seg, "%") {
		return seg
	}
	decoded, err := url.PathUnescape(seg)
	if err != nil {
		return seg
	}
	return decoded
}

func isPinFallbackFailure(failure *SdkError) bool {
	if failure == nil {
		return false
	}
	return failure.Kind == KindNetwork || failure.Kind == KindTimeout || (failure.Kind == KindHTTP && failure.Status >= 500)
}
