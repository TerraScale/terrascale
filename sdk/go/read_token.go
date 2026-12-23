package terrascale

import (
	"encoding/base64"
	"encoding/json"
	"net/http"
	"net/url"
	"strings"
	"sync"
	"sync/atomic"
	"time"
)

const (
	HeaderReadToken        = "X-TerraScale-Read-Token"
	defaultFilesURL        = "https://files.terrascale.tech"
	readTokenMarginSeconds = 30
	maxReadTokenLength     = 4096
)

var canonReadToken = http.CanonicalHeaderKey(HeaderReadToken)

type readTokenClaims struct {
	ProjectID string `json:"p"`
	Scope     string `json:"s"`
	Exp       int64  `json:"exp"`
	Sub       string `json:"sub"`
}

type cachedReadToken struct {
	projectID string
	raw       string
	header    []string
	exp       int64
}

type readTokenCache struct {
	nonEmpty        atomic.Bool
	mu              sync.Mutex
	entries         map[string]*cachedReadToken
	inferredProject string
	owner           string
}

func newReadTokenCache() *readTokenCache {
	return &readTokenCache{}
}

func (c *readTokenCache) empty() bool {
	return c == nil || !c.nonEmpty.Load()
}

func parseReadToken(raw string) (string, readTokenClaims, bool) {
	trimmed := strings.TrimSpace(raw)
	if trimmed == "" || len(trimmed) > maxReadTokenLength {
		return "", readTokenClaims{}, false
	}
	for i := 0; i < len(trimmed); i++ {
		c := trimmed[i]
		if c == '\r' || c == '\n' || c == 0 {
			return "", readTokenClaims{}, false
		}
	}
	firstDot := strings.IndexByte(trimmed, '.')
	if firstDot <= 0 {
		return "", readTokenClaims{}, false
	}
	if trimmed[:firstDot] != "v0" {
		return "", readTokenClaims{}, false
	}
	rest := trimmed[firstDot+1:]
	secondDot := strings.IndexByte(rest, '.')
	if secondDot <= 0 || secondDot == len(rest)-1 {
		return "", readTokenClaims{}, false
	}
	encodedPayload := rest[:secondDot]
	sig := rest[secondDot+1:]
	if strings.IndexByte(sig, '.') >= 0 {
		return "", readTokenClaims{}, false
	}
	payloadBytes, err := base64.RawURLEncoding.DecodeString(encodedPayload)
	if err != nil || len(payloadBytes) == 0 {
		return "", readTokenClaims{}, false
	}
	var claims readTokenClaims
	if err := json.Unmarshal(payloadBytes, &claims); err != nil {
		return "", readTokenClaims{}, false
	}
	if claims.ProjectID == "" || claims.Scope != "read" || claims.Exp <= 0 {
		return "", readTokenClaims{}, false
	}
	return trimmed, claims, true
}

func (c *readTokenCache) observe(raw, owner string, inferred bool, now time.Time) bool {
	trimmed, claims, ok := parseReadToken(raw)
	if !ok {
		return false
	}
	nowSec := now.Unix()
	if claims.Exp-nowSec <= readTokenMarginSeconds {
		return false
	}
	c.mu.Lock()
	defer c.mu.Unlock()
	if c.owner != owner {
		c.entries = nil
		c.inferredProject = ""
		c.owner = owner
	}
	if c.entries == nil {
		c.entries = make(map[string]*cachedReadToken, 4)
	}
	if existing := c.entries[claims.ProjectID]; existing != nil && existing.exp > claims.Exp && existing.exp-nowSec > readTokenMarginSeconds {
		if inferred {
			c.inferredProject = claims.ProjectID
		}
		return false
	}
	c.entries[claims.ProjectID] = &cachedReadToken{
		projectID: claims.ProjectID,
		raw:       trimmed,
		header:    []string{"Bearer " + trimmed},
		exp:       claims.Exp,
	}
	c.nonEmpty.Store(true)
	if inferred {
		c.inferredProject = claims.ProjectID
	}
	return true
}

func (c *readTokenCache) get(projectID, owner string, now time.Time) *cachedReadToken {
	if c == nil || !c.nonEmpty.Load() {
		return nil
	}
	c.mu.Lock()
	defer c.mu.Unlock()
	if c.owner != owner {
		return nil
	}
	key := projectID
	if key == "" {
		key = c.inferredProject
	}
	if key == "" || c.entries == nil {
		return nil
	}
	entry := c.entries[key]
	if entry == nil {
		return nil
	}
	if entry.exp-now.Unix() <= readTokenMarginSeconds {
		delete(c.entries, key)
		if c.inferredProject == key {
			c.inferredProject = ""
		}
		if len(c.entries) == 0 {
			c.nonEmpty.Store(false)
		}
		return nil
	}
	return entry
}

func (c *readTokenCache) evict(projectID, raw string) {
	c.mu.Lock()
	defer c.mu.Unlock()
	if c.entries == nil {
		return
	}
	if entry := c.entries[projectID]; entry != nil && entry.raw == raw {
		delete(c.entries, projectID)
		if c.inferredProject == projectID {
			c.inferredProject = ""
		}
		if len(c.entries) == 0 {
			c.nonEmpty.Store(false)
		}
	}
}

func (c *readTokenCache) clear() {
	c.mu.Lock()
	defer c.mu.Unlock()
	c.entries = nil
	c.inferredProject = ""
	c.nonEmpty.Store(false)
}

func isInferredProjectPath(path string) bool {
	return strings.HasPrefix(path, "/databases/") || strings.HasPrefix(path, "/buckets/")
}

func resolveFilesURL(baseRoot string, parsedBase *url.URL, explicit string) (string, error) {
	trimmed := strings.TrimSpace(explicit)
	if trimmed != "" {
		parsed, err := url.Parse(trimmed)
		if err != nil || (parsed.Scheme != "http" && parsed.Scheme != "https") || parsed.Host == "" {
			return "", validationError("ClientOptions.FilesURL must be an absolute http or https URL.")
		}
		return trimTrailingSlashes(trimmed), nil
	}
	host := parsedBase.Hostname()
	if strings.EqualFold(host, "terrascale.tech") || strings.EqualFold(host, "www.terrascale.tech") {
		return defaultFilesURL, nil
	}
	return trimTrailingSlashes(baseRoot), nil
}
