package terrascale

import (
	"context"
	"encoding/json"
	"net/http"
	"time"
)

type ProjectsClient struct {
	t *transport
}

func (c *Client) Projects() *ProjectsClient {
	return &ProjectsClient{t: c.t}
}

type CreateApiKeyOptions struct {
	Scopes           []ApiKeyScope
	ExpiresAt        time.Time
	ExpiresAtText    string
	LegacyFullAccess bool
	Tenants          *ApiKeyTenants
	ProjectDatabases *bool
}

func acctFieldsBody(pairs ...string) json.RawMessage {
	size := 2
	for _, p := range pairs {
		size += len(p) + 4
	}
	b := make([]byte, 0, size+size/8)
	b = append(b, '{')
	for i := 0; i+1 < len(pairs); i += 2 {
		if i > 0 {
			b = append(b, ',')
		}
		b = appendJSONString(b, pairs[i])
		b = append(b, ':')
		b = appendJSONString(b, pairs[i+1])
	}
	return append(b, '}')
}

func acctPageCall(path string, opts *PageOptions) *call {
	c := &call{method: http.MethodGet, path: path}
	if opts != nil {
		var q queryParams
		opts.apply(&q)
		c.query = &q
	}
	return c
}

func (p *ProjectsClient) List(ctx context.Context, opts *PageOptions) ([]ProjectInfo, error) {
	return fetchItems[ProjectInfo](ctx, p.t, acctPageCall("/projects", opts))
}

func (p *ProjectsClient) ListPage(ctx context.Context, opts *PageOptions) (*Page[ProjectInfo], error) {
	return fetchPage[ProjectInfo](ctx, p.t, acctPageCall("/projects", opts), "items")
}

func (p *ProjectsClient) Get(ctx context.Context, projectID string) (*ProjectInfo, error) {
	path, err := pathOf("projects", projectID)
	if err != nil {
		return nil, err
	}
	return fetchJSON[ProjectInfo](ctx, p.t, &call{method: http.MethodGet, path: path})
}

func (p *ProjectsClient) Create(ctx context.Context, name string) (*ProjectInfo, error) {
	return fetchJSON[ProjectInfo](ctx, p.t, &call{method: http.MethodPost, path: "/projects", json: acctFieldsBody("name", name)})
}

func (p *ProjectsClient) Update(ctx context.Context, projectID string, input UpdateProjectRequest) (*ProjectInfo, error) {
	path, err := pathOf("projects", projectID)
	if err != nil {
		return nil, err
	}
	return fetchJSON[ProjectInfo](ctx, p.t, &call{method: http.MethodPatch, path: path, json: acctFieldsBody("name", input.Name)})
}

func (p *ProjectsClient) Delete(ctx context.Context, projectID string) (*DeletedResponse, error) {
	path, err := pathOf("projects", projectID)
	if err != nil {
		return nil, err
	}
	return fetchJSON[DeletedResponse](ctx, p.t, &call{method: http.MethodDelete, path: path, idem: true})
}

func (p *ProjectsClient) ListKeys(ctx context.Context, projectID string, opts *PageOptions) ([]ApiKeyInfo, error) {
	path, err := pathOf("projects", projectID, "keys")
	if err != nil {
		return nil, err
	}
	return fetchItems[ApiKeyInfo](ctx, p.t, acctPageCall(path, opts))
}

func (p *ProjectsClient) ListKeysPage(ctx context.Context, projectID string, opts *PageOptions) (*Page[ApiKeyInfo], error) {
	path, err := pathOf("projects", projectID, "keys")
	if err != nil {
		return nil, err
	}
	return fetchPage[ApiKeyInfo](ctx, p.t, acctPageCall(path, opts), "items")
}

func createKeyBody(name string, opts *CreateApiKeyOptions) (json.RawMessage, error) {
	b := make([]byte, 0, 96+len(name))
	b = append(b, `{"name":`...)
	b = appendJSONString(b, name)
	if opts != nil {
		if opts.Scopes != nil {
			b = append(b, `,"scopes":[`...)
			for i, s := range opts.Scopes {
				if i > 0 {
					b = append(b, ',')
				}
				b = appendJSONString(b, string(s))
			}
			b = append(b, ']')
		}
		if !opts.ExpiresAt.IsZero() {
			b = append(b, `,"expiresAt":`...)
			b = appendJSONString(b, FormatTime(opts.ExpiresAt))
		} else if opts.ExpiresAtText != "" {
			b = append(b, `,"expiresAt":`...)
			b = appendJSONString(b, opts.ExpiresAtText)
		}
		if opts.LegacyFullAccess {
			b = append(b, `,"legacyFullAccess":true`...)
		}
		if opts.Tenants != nil {
			raw, err := json.Marshal(opts.Tenants)
			if err != nil {
				return nil, invalidRequestError("Failed to encode CreateApiKeyOptions.Tenants: "+err.Error(), err)
			}
			b = append(b, `,"tenants":`...)
			b = append(b, raw...)
		}
		if opts.ProjectDatabases != nil {
			b = append(b, `,"projectDatabases":`...)
			if *opts.ProjectDatabases {
				b = append(b, "true"...)
			} else {
				b = append(b, "false"...)
			}
		}
	}
	return append(b, '}'), nil
}

func (p *ProjectsClient) CreateKey(ctx context.Context, projectID, name string, opts *CreateApiKeyOptions) (*CreatedApiKeyResponse, error) {
	path, err := pathOf("projects", projectID, "keys")
	if err != nil {
		return nil, err
	}
	body, err := createKeyBody(name, opts)
	if err != nil {
		return nil, err
	}
	return fetchJSON[CreatedApiKeyResponse](ctx, p.t, &call{method: http.MethodPost, path: path, json: body})
}

func (p *ProjectsClient) AddFunctionsAccess(ctx context.Context, projectID, keyID string) (*ApiKeyInfo, error) {
	path, err := pathOf("projects", projectID, "keys", keyID, "functions-access")
	if err != nil {
		return nil, err
	}
	return fetchJSON[ApiKeyInfo](ctx, p.t, &call{method: http.MethodPost, path: path})
}

func (p *ProjectsClient) RotateKey(ctx context.Context, projectID, keyID string) (*CreatedApiKeyResponse, error) {
	path, err := pathOf("projects", projectID, "keys", keyID, "rotate")
	if err != nil {
		return nil, err
	}
	return fetchJSON[CreatedApiKeyResponse](ctx, p.t, &call{method: http.MethodPost, path: path})
}

func (p *ProjectsClient) DeleteKey(ctx context.Context, projectID, keyID string) (*DeletedResponse, error) {
	path, err := pathOf("projects", projectID, "keys", keyID)
	if err != nil {
		return nil, err
	}
	return fetchJSON[DeletedResponse](ctx, p.t, &call{method: http.MethodDelete, path: path, idem: true})
}

func (p *ProjectsClient) RevokeKey(ctx context.Context, projectID, keyID string) (*DeletedResponse, error) {
	return p.DeleteKey(ctx, projectID, keyID)
}

func (p *ProjectsClient) ListDatabases(ctx context.Context, projectID string, opts *PageOptions) ([]DatabaseInfo, error) {
	path, err := pathOf("projects", projectID, "databases")
	if err != nil {
		return nil, err
	}
	return fetchItems[DatabaseInfo](ctx, p.t, acctPageCall(path, opts))
}

func (p *ProjectsClient) ListDatabasesPage(ctx context.Context, projectID string, opts *PageOptions) (*Page[DatabaseInfo], error) {
	path, err := pathOf("projects", projectID, "databases")
	if err != nil {
		return nil, err
	}
	return fetchPage[DatabaseInfo](ctx, p.t, acctPageCall(path, opts), "items")
}

func (p *ProjectsClient) GetDatabase(ctx context.Context, projectID, database string) (*DatabaseDetails, error) {
	path, err := pathOf("projects", projectID, "databases", database)
	if err != nil {
		return nil, err
	}
	return fetchJSON[DatabaseDetails](ctx, p.t, &call{method: http.MethodGet, path: path})
}

func (p *ProjectsClient) CreateDatabase(ctx context.Context, projectID, name string, opts ...CreateDatabaseOptions) (*DatabaseInfo, error) {
	path, err := pathOf("projects", projectID, "databases")
	if err != nil {
		return nil, err
	}
	return fetchJSON[DatabaseInfo](ctx, p.t, &call{method: http.MethodPost, path: path, json: createDatabaseBody(name, opts)})
}

func createDatabaseBody(name string, opts []CreateDatabaseOptions) map[string]any {
	body := map[string]any{"name": name}
	if len(opts) > 0 && opts[0].Regions != nil {
		regions := make([]string, len(opts[0].Regions))
		copy(regions, opts[0].Regions)
		body["regions"] = regions
	}
	if len(opts) > 0 && opts[0].Consistency != "" {
		body["consistency"] = opts[0].Consistency
	}
	return body
}

func (p *ProjectsClient) SetDatabaseConsistency(ctx context.Context, projectID, database string, consistency DatabaseConsistency) (*DatabaseInfo, error) {
	path, err := pathOf("projects", projectID, "databases", database)
	if err != nil {
		return nil, err
	}
	return fetchJSON[DatabaseInfo](ctx, p.t, &call{method: http.MethodPatch, path: path, json: map[string]any{"consistency": consistency}, idem: true})
}

func (p *ProjectsClient) DeleteDatabase(ctx context.Context, projectID, database string) (*DeletedResponse, error) {
	path, err := pathOf("projects", projectID, "databases", database)
	if err != nil {
		return nil, err
	}
	return fetchJSON[DeletedResponse](ctx, p.t, &call{method: http.MethodDelete, path: path, idem: true})
}
