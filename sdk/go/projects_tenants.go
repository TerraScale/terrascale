package terrascale

import (
	"context"
	"encoding/json"
	"net/http"
)

const (
	TenantAccessNone     = "none"
	TenantAccessAll      = "all"
	TenantAccessSelected = "selected"
)

type ApiKeyTenants struct {
	Mode               string   `json:"mode"`
	IDs                []string `json:"ids,omitempty"`
	Types              []string `json:"types,omitempty"`
	ExternalIDPrefixes []string `json:"externalIdPrefixes,omitempty"`
	Derived            bool     `json:"derived,omitempty"`
}

type UpdateApiKeyRequest struct {
	Scopes           []string       `json:"scopes,omitempty"`
	LegacyFullAccess bool           `json:"legacyFullAccess,omitempty"`
	Tenants          *ApiKeyTenants `json:"tenants,omitempty"`
	ProjectDatabases *bool          `json:"projectDatabases,omitempty"`
}

type updateApiKeyWire struct {
	Scopes           *[]string      `json:"scopes,omitempty"`
	LegacyFullAccess bool           `json:"legacyFullAccess,omitempty"`
	Tenants          *ApiKeyTenants `json:"tenants,omitempty"`
	ProjectDatabases *bool          `json:"projectDatabases,omitempty"`
}

func (r UpdateApiKeyRequest) MarshalJSON() ([]byte, error) {
	wire := updateApiKeyWire{
		LegacyFullAccess: r.LegacyFullAccess,
		Tenants:          r.Tenants,
		ProjectDatabases: r.ProjectDatabases,
	}
	if r.Scopes != nil {
		scopes := make([]string, len(r.Scopes))
		copy(scopes, r.Scopes)
		wire.Scopes = &scopes
	}
	return json.Marshal(wire)
}

type KeyTenantReach struct {
	TenantID   string `json:"tenantId"`
	TenantType string `json:"tenantType"`
	Via        string `json:"via"`
	FirstAt    string `json:"firstAt"`
	LastAt     string `json:"lastAt"`
}

type KeyTenantReachResponse struct {
	KeyID         string           `json:"keyId"`
	Items         []KeyTenantReach `json:"items"`
	RetentionDays int              `json:"retentionDays"`
	Incomplete    bool             `json:"incomplete,omitempty"`
}

type IssueTenantTokenRequest struct {
	TenantID   string   `json:"tenantId"`
	Scopes     []string `json:"scopes,omitempty"`
	TTLSeconds int      `json:"ttlSeconds,omitempty"`
}

type TenantTokenResponse struct {
	Token     string   `json:"token"`
	TenantID  string   `json:"tenantId"`
	Scopes    []string `json:"scopes"`
	ExpiresAt string   `json:"expiresAt"`
}

type CurrentKeyInfo struct {
	KeyID            string         `json:"keyId"`
	ProjectID        string         `json:"projectId"`
	Name             string         `json:"name,omitempty"`
	Scopes           []string       `json:"scopes"`
	Tenants          *ApiKeyTenants `json:"tenants,omitempty"`
	ProjectDatabases bool           `json:"projectDatabases,omitempty"`
	TenantTokens     bool           `json:"tenantTokens"`
	TenantID         string         `json:"tenantId,omitempty"`
	ExpiresAt        string         `json:"expiresAt,omitempty"`
}

func (p *ProjectsClient) UpdateKey(ctx context.Context, projectID, keyID string, req UpdateApiKeyRequest) (*ApiKeyInfo, error) {
	path, err := pathOf("projects", projectID, "keys", keyID)
	if err != nil {
		return nil, err
	}
	return fetchJSON[ApiKeyInfo](ctx, p.t, &call{method: http.MethodPatch, path: path, json: req})
}

func (p *ProjectsClient) ListKeyTenants(ctx context.Context, projectID, keyID string) (*KeyTenantReachResponse, error) {
	path, err := pathOf("projects", projectID, "keys", keyID, "tenants")
	if err != nil {
		return nil, err
	}
	return fetchJSON[KeyTenantReachResponse](ctx, p.t, &call{method: http.MethodGet, path: path})
}

func (p *ProjectsClient) IssueTenantToken(ctx context.Context, projectID string, req IssueTenantTokenRequest) (*TenantTokenResponse, error) {
	path, err := pathOf("projects", projectID, "tenant-tokens")
	if err != nil {
		return nil, err
	}
	return fetchJSON[TenantTokenResponse](ctx, p.t, &call{method: http.MethodPost, path: path, json: req})
}

func (p *ProjectsClient) CurrentKey(ctx context.Context) (*CurrentKeyInfo, error) {
	return fetchJSON[CurrentKeyInfo](ctx, p.t, &call{method: http.MethodGet, path: "/auth/key"})
}
