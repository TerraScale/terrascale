package terrascale

import (
	"crypto/hmac"
	"crypto/sha256"
	"encoding/base64"
	"encoding/json"
	"strings"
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

func NewTenantTokenMinter(apiKeySecret, keyID, projectID string, defaultScopes []string, now func() time.Time) (*TenantTokenMinter, error) {
	if !strings.HasPrefix(apiKeySecret, "ts_key_") || keyID == "" || projectID == "" {
		return nil, validationError("a tenant token minter needs the ts_key_ secret, its key id and its project id")
	}
	if len(defaultScopes) == 0 {
		defaultScopes = []string{"db:read", "db:write"}
	}
	if now == nil {
		now = time.Now
	}
	mac := hmac.New(sha256.New, []byte(apiKeySecret))
	mac.Write([]byte("terrascale:tenant-token:v1"))
	return &TenantTokenMinter{keyID: keyID, projectID: projectID, defaultScopes: defaultScopes, signingKey: mac.Sum(nil), now: now}, nil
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
		switch scope {
		case "db:read", "db:write", "db:admin", "live:subscribe":
		default:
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
