package terrascale

import (
	"context"
	"net/http"
)

type FeatureOverride struct {
	TenantID string `json:"tenantId"`
	Enabled  bool   `json:"enabled"`
}

type FeatureGate struct {
	Key       string            `json:"key"`
	Enabled   bool              `json:"enabled"`
	Overrides []FeatureOverride `json:"overrides"`
}

type FeatureSource string

const (
	FeatureSourceTenant  FeatureSource = "tenant"
	FeatureSourceDefault FeatureSource = "default"
	FeatureSourceMissing FeatureSource = "missing"
)

type FeatureEvaluation struct {
	Key     string        `json:"key"`
	Enabled bool          `json:"enabled"`
	Source  FeatureSource `json:"source"`
}

type FeatureGatesClient struct {
	t         *transport
	projectID string
}

func (a *AuthClient) Features(projectID string) *FeatureGatesClient {
	return &FeatureGatesClient{t: a.t, projectID: projectID}
}

func (f *FeatureGatesClient) ProjectID() string {
	return f.projectID
}

func (f *FeatureGatesClient) List(ctx context.Context) ([]FeatureGate, error) {
	path, err := pathOf("projects", f.projectID, "auth", "features")
	if err != nil {
		return nil, err
	}
	return fetchItems[FeatureGate](ctx, f.t, &call{method: http.MethodGet, path: path})
}

func featureQuery(tenantID *string) *queryParams {
	if tenantID == nil {
		return nil
	}
	return &queryParams{pairs: []string{"tenantId", *tenantID}}
}

func (f *FeatureGatesClient) Evaluate(ctx context.Context, key string, tenantID *string) (*FeatureEvaluation, error) {
	path, err := pathOf("projects", f.projectID, "auth", "features", key)
	if err != nil {
		return nil, err
	}
	return fetchJSON[FeatureEvaluation](ctx, f.t, &call{method: http.MethodGet, path: path, query: featureQuery(tenantID)})
}

type setFeatureBody struct {
	Enabled  bool    `json:"enabled"`
	TenantID *string `json:"tenantId,omitempty"`
}

func (f *FeatureGatesClient) SetDefault(ctx context.Context, key string, enabled bool) error {
	return f.set(ctx, key, setFeatureBody{Enabled: enabled})
}

func (f *FeatureGatesClient) SetOverride(ctx context.Context, key, tenantID string, enabled bool) error {
	return f.set(ctx, key, setFeatureBody{Enabled: enabled, TenantID: &tenantID})
}

func (f *FeatureGatesClient) set(ctx context.Context, key string, body setFeatureBody) error {
	path, err := pathOf("projects", f.projectID, "auth", "features", key)
	if err != nil {
		return err
	}
	return f.t.do(ctx, &call{method: http.MethodPut, path: path, json: body, idem: true}, nil)
}

func (f *FeatureGatesClient) RemoveOverride(ctx context.Context, key, tenantID string) error {
	return f.remove(ctx, key, &tenantID)
}

func (f *FeatureGatesClient) Delete(ctx context.Context, key string) error {
	return f.remove(ctx, key, nil)
}

func (f *FeatureGatesClient) remove(ctx context.Context, key string, tenantID *string) error {
	path, err := pathOf("projects", f.projectID, "auth", "features", key)
	if err != nil {
		return err
	}
	return f.t.do(ctx, &call{method: http.MethodDelete, path: path, query: featureQuery(tenantID), idem: true}, nil)
}
