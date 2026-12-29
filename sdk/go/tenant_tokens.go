package terrascale

import (
	"context"
	"crypto/hmac"
	"crypto/sha256"
	"encoding/base64"
	"encoding/json"
	"fmt"
	"log/slog"
	"strings"
	"sync"
	"time"
)

const (
	TenantTokenPrefix         = "ts_tt_"
	TenantTokenDefaultSeconds = 900
	TenantTokenMaxSeconds     = 3600
)

type TenantTokenMinter struct {
	keyID         string
	projectID     string
	defaultScopes []string
	signingKey    []byte
	now           func() time.Time
}

type tenantTokenPayload struct {
	V   int    `json:"v"`
	K   string `json:"k"`
	P   string `json:"p"`
	T   string `json:"t"`
	S   string `json:"s"`
	Iat int64  `json:"iat"`
	Exp int64  `json:"exp"`
}

func isTenantTokenScope(scope string) bool {
	switch scope {
	case "db:read", "db:write", "db:admin", "live:subscribe":
		return true
	}
	return false
}

func NewTenantTokenMinter(apiKeySecret, keyID, projectID string, defaultScopes []string, now func() time.Time) (*TenantTokenMinter, error) {
	if !strings.HasPrefix(apiKeySecret, "ts_key_") || keyID == "" || projectID == "" {
		return nil, validationError("a tenant token minter needs the ts_key_ secret, its key id and its project id")
	}
	var resolved []string
	if len(defaultScopes) == 0 {
		resolved = []string{"db:read", "db:write"}
	} else {
		seen := make(map[string]struct{}, len(defaultScopes))
		resolved = make([]string, 0, len(defaultScopes))
		for _, scope := range defaultScopes {
			if !isTenantTokenScope(scope) {
				continue
			}
			if _, dup := seen[scope]; !dup {
				seen[scope] = struct{}{}
				resolved = append(resolved, scope)
			}
		}
		if len(resolved) == 0 {
			return nil, validationError("defaultScopes must include at least one of db:read, db:write, db:admin or live:subscribe")
		}
	}
	if now == nil {
		now = time.Now
	}
	mac := hmac.New(sha256.New, []byte(apiKeySecret))
	mac.Write([]byte("terrascale:tenant-token:v1"))
	return &TenantTokenMinter{keyID: keyID, projectID: projectID, defaultScopes: resolved, signingKey: mac.Sum(nil), now: now}, nil
}

func NewTenantTokenMinterFromKey(ctx context.Context, c *Client, apiKeySecret string) (*TenantTokenMinter, error) {
	if c == nil {
		return nil, validationError("client must not be nil")
	}
	if !strings.HasPrefix(apiKeySecret, "ts_key_") {
		return nil, validationError("a tenant token minter needs the ts_key_ secret")
	}
	key, err := c.Projects().CurrentKey(ctx)
	if err != nil {
		return nil, err
	}
	if !key.TenantTokens {
		return nil, validationError("This key was created before tenant tokens existed. Rotate it or create a new key.")
	}
	return NewTenantTokenMinter(apiKeySecret, key.KeyID, key.ProjectID, key.Scopes, nil)
}

func (m *TenantTokenMinter) Mint(tenantID string, scopes []string, lifetime time.Duration) (string, error) {
	if !isTenantID(tenantID) {
		return "", validationError("tenantID must be a 32-character tenant id")
	}
	if len(scopes) == 0 {
		scopes = m.defaultScopes
	}
	seen := make(map[string]struct{}, len(scopes))
	chosen := make([]string, 0, len(scopes))
	for _, scope := range scopes {
		if !isTenantTokenScope(scope) {
			return "", validationError("tenant tokens carry only db:read, db:write, db:admin and live:subscribe")
		}
		if _, dup := seen[scope]; !dup {
			seen[scope] = struct{}{}
			chosen = append(chosen, scope)
		}
	}
	if lifetime == 0 {
		lifetime = TenantTokenDefaultSeconds * time.Second
	}
	seconds := int64((lifetime + time.Second - 1) / time.Second)
	if seconds < 1 || seconds > TenantTokenMaxSeconds {
		return "", validationError("lifetime must be between 1 second and 1 hour")
	}
	iat := m.now().Unix()
	payload, err := json.Marshal(tenantTokenPayload{V: 1, K: m.keyID, P: m.projectID, T: tenantID, S: strings.Join(chosen, ","), Iat: iat, Exp: iat + seconds})
	if err != nil {
		return "", validationError("tenant token payload could not be encoded")
	}
	signed := TenantTokenPrefix + base64.RawURLEncoding.EncodeToString(payload)
	mac := hmac.New(sha256.New, m.signingKey)
	mac.Write([]byte(signed))
	return signed + "." + base64.RawURLEncoding.EncodeToString(mac.Sum(nil)), nil
}

func (c *Client) ForTenant(minter *TenantTokenMinter, tenantID string, scopes []string, lifetime time.Duration) (*Client, error) {
	if c == nil {
		return nil, validationError("client must not be nil")
	}
	if minter == nil {
		return nil, validationError("minter must not be nil")
	}
	var copiedScopes []string
	if len(scopes) > 0 {
		copiedScopes = make([]string, len(scopes))
		copy(copiedScopes, scopes)
	}
	effectiveLifetime := lifetime
	if effectiveLifetime == 0 {
		effectiveLifetime = TenantTokenDefaultSeconds * time.Second
	}
	initial, err := minter.Mint(tenantID, copiedScopes, lifetime)
	if err != nil {
		return nil, err
	}
	skew := min(30*time.Second, effectiveLifetime/4)
	seconds := int64((effectiveLifetime + time.Second - 1) / time.Second)
	validFor := time.Duration(seconds) * time.Second
	var mu sync.Mutex
	cached := initial
	refreshAt := minter.now().Add(validFor - skew)
	provider := func(_ context.Context, req TokenRequest) (string, error) {
		mu.Lock()
		defer mu.Unlock()
		now := minter.now()
		if !req.Refresh && cached != "" && now.Before(refreshAt) {
			return cached, nil
		}
		tok, mintErr := minter.Mint(tenantID, copiedScopes, lifetime)
		if mintErr != nil {
			return "", mintErr
		}
		cached = tok
		refreshAt = now.Add(validFor - skew)
		return tok, nil
	}
	return &Client{t: c.t.derive(newTransport(c.t.cfg, "", nil, newTokenSource(provider), c.t.bookmark.Get()))}, nil
}

func (r TenantTokenResponse) Format(f fmt.State, _ rune) { formatRedacted(f, r, "Token") }
func (r TenantTokenResponse) LogValue() slog.Value       { return logRedacted(r, "Token") }

func isTenantID(value string) bool {
	if len(value) != 32 {
		return false
	}
	for i := 0; i < len(value); i++ {
		c := value[i]
		if (c < '0' || c > '9') && (c < 'a' || c > 'f') {
			return false
		}
	}
	return true
}
