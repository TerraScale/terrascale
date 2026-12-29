package terrascale

import (
	"context"
	"net/http"
	"strconv"
)

type TenancyClient struct {
	t         *transport
	projectID string
}

func (c *Client) Tenancy(projectID string) *TenancyClient {
	return &TenancyClient{t: c.t, projectID: projectID}
}

func (p *ProjectsClient) Tenancy(projectID string) *TenancyClient {
	return &TenancyClient{t: p.t, projectID: projectID}
}

func (c *Client) DBFor(info DatabaseInfo) *Database {
	return newDatabase(c.t, info.ProjectID, info.Name)
}

func (p *ProjectsClient) DBFor(info DatabaseInfo) *Database {
	return newDatabase(p.t, info.ProjectID, info.Name)
}

func (tc *TenancyClient) ProjectID() string {
	return tc.projectID
}

func (tc *TenancyClient) DB(info DatabaseInfo) *Database {
	projectID := info.ProjectID
	if projectID == "" {
		projectID = tc.projectID
	}
	return newDatabase(tc.t, projectID, info.Name)
}

func (tc *TenancyClient) path(rest ...string) (string, error) {
	segments := make([]string, 0, len(rest)+2)
	segments = append(segments, "projects", tc.projectID)
	segments = append(segments, rest...)
	return pathOf(segments...)
}

func (tc *TenancyClient) Settings(ctx context.Context) (*TenancySettings, error) {
	path, err := tc.path("tenancy")
	if err != nil {
		return nil, err
	}
	return fetchJSON[TenancySettings](ctx, tc.t, &call{method: http.MethodGet, path: path})
}

func (tc *TenancyClient) UpdateSettings(ctx context.Context, settings TenancySettings) (*TenancySettings, error) {
	path, err := tc.path("tenancy")
	if err != nil {
		return nil, err
	}
	if settings.Types == nil {
		settings.Types = []TenantTypeDefinition{}
	}
	return fetchJSON[TenancySettings](ctx, tc.t, &call{method: http.MethodPut, path: path, json: settings, idem: true})
}

func (tc *TenancyClient) ListTenants(ctx context.Context, opts *TenantListOptions) (*TenantListResponse, error) {
	path, err := tc.path("tenants")
	if err != nil {
		return nil, err
	}
	c := &call{method: http.MethodGet, path: path}
	if opts != nil {
		var q queryParams
		opts.apply(&q)
		c.query = &q
	}
	return fetchJSON[TenantListResponse](ctx, tc.t, c)
}

func (tc *TenancyClient) EnsureTenant(ctx context.Context, input EnsureTenantRequest) (*TenantInfo, error) {
	path, err := tc.path("tenants")
	if err != nil {
		return nil, err
	}
	return fetchJSON[TenantInfo](ctx, tc.t, &call{method: http.MethodPost, path: path, json: input, idem: true})
}

func (tc *TenancyClient) GetPersonalTenant(ctx context.Context, app, userID string) (*TenantInfo, error) {
	path, err := tc.path("apps", app, "users", userID, "tenant")
	if err != nil {
		return nil, err
	}
	return fetchJSON[TenantInfo](ctx, tc.t, &call{method: http.MethodGet, path: path})
}

func (tc *TenancyClient) GetTenant(ctx context.Context, tenantID string) (*TenantInfo, error) {
	path, err := tc.path("tenants", tenantID)
	if err != nil {
		return nil, err
	}
	return fetchJSON[TenantInfo](ctx, tc.t, &call{method: http.MethodGet, path: path})
}

func (tc *TenancyClient) DeleteTenant(ctx context.Context, tenantID string) (*DeletedResponse, error) {
	path, err := tc.path("tenants", tenantID)
	if err != nil {
		return nil, err
	}
	return fetchJSON[DeletedResponse](ctx, tc.t, &call{method: http.MethodDelete, path: path, idem: true})
}

func (tc *TenancyClient) EnsureTenantDatabase(ctx context.Context, tenantID string, spec TenantDatabaseSpec) (*DatabaseInfo, error) {
	path, err := tc.path("tenants", tenantID, "databases")
	if err != nil {
		return nil, err
	}
	return fetchJSON[DatabaseInfo](ctx, tc.t, &call{method: http.MethodPost, path: path, json: spec, idem: true})
}

func (tc *TenancyClient) TenantDB(ctx context.Context, tenantID string, spec TenantDatabaseSpec) (*Database, *DatabaseInfo, error) {
	info, err := tc.EnsureTenantDatabase(ctx, tenantID, spec)
	if err != nil {
		return nil, nil, err
	}
	return tc.DB(*info), info, nil
}

func (tc *TenancyClient) DatabaseDirectory(ctx context.Context, opts *DatabaseDirectoryOptions) (*DatabaseDirectoryPage, error) {
	path, err := tc.path("database-directory")
	if err != nil {
		return nil, err
	}
	if opts != nil && opts.AcrossTenants && opts.TenantID != "" {
		return nil, validationError("AcrossTenants cannot be combined with TenantID.")
	}
	c := &call{method: http.MethodGet, path: path}
	if opts != nil {
		var q queryParams
		opts.apply(&q)
		c.query = &q
	}
	return fetchJSON[DatabaseDirectoryPage](ctx, tc.t, c)
}

func (tc *TenancyClient) ListSchemaTemplates(ctx context.Context, opts *PageOptions) (*SchemaTemplateList, error) {
	path, err := tc.path("schema-templates")
	if err != nil {
		return nil, err
	}
	return fetchJSON[SchemaTemplateList](ctx, tc.t, acctPageCall(path, opts))
}

func (tc *TenancyClient) GetSchemaTemplate(ctx context.Context, template string, version int) (*SchemaTemplateInfo, error) {
	path, err := tc.path("schema-templates", template, strconv.Itoa(version))
	if err != nil {
		return nil, err
	}
	return fetchJSON[SchemaTemplateInfo](ctx, tc.t, &call{method: http.MethodGet, path: path})
}

func (tc *TenancyClient) CreateSchemaTemplate(ctx context.Context, input SchemaTemplateRequest) (*SchemaTemplateInfo, error) {
	path, err := tc.path("schema-templates")
	if err != nil {
		return nil, err
	}
	if input.Collections == nil {
		input.Collections = []CreateCollectionRequest{}
	}
	return fetchJSON[SchemaTemplateInfo](ctx, tc.t, &call{method: http.MethodPost, path: path, json: input})
}

func (tc *TenancyClient) RolloutSchema(ctx context.Context, input SchemaRolloutRequest) (*SchemaRolloutResult, error) {
	path, err := tc.path("schema-rollouts")
	if err != nil {
		return nil, err
	}
	if input.Databases == nil {
		input.Databases = []string{}
	}
	return fetchJSON[SchemaRolloutResult](ctx, tc.t, &call{method: http.MethodPost, path: path, json: input})
}

func (tc *TenancyClient) ProvisionTenantDatabase(ctx context.Context, tenant EnsureTenantRequest, spec TenantDatabaseSpec) (*ProvisionedTenantDatabase, error) {
	ensured, err := tc.EnsureTenant(ctx, tenant)
	if err != nil {
		return nil, err
	}
	database, err := tc.EnsureTenantDatabase(ctx, ensured.ID, spec)
	if err != nil {
		return nil, err
	}
	return &ProvisionedTenantDatabase{Tenant: *ensured, Database: *database}, nil
}

func (tc *TenancyClient) PreviewSchemaRollout(ctx context.Context, template string, version int, databases []string) (*SchemaRolloutResult, error) {
	return tc.RolloutSchema(ctx, SchemaRolloutRequest{Template: template, Version: version, Databases: databases, Preview: Bool(true)})
}

func (tc *TenancyClient) ApplySchemaRollout(ctx context.Context, template string, version int, databases []string) (*SchemaRolloutResult, error) {
	return tc.RolloutSchema(ctx, SchemaRolloutRequest{Template: template, Version: version, Databases: databases, Preview: Bool(false)})
}
