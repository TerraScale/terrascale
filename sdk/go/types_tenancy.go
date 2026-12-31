package terrascale

type TenantFieldDefinition struct {
	Name     string `json:"name"`
	Type     string `json:"type"`
	Required bool   `json:"required,omitempty"`
}

type TenantDatabaseSpec struct {
	Name        string              `json:"name"`
	Environment string              `json:"environment,omitempty"`
	Service     string              `json:"service,omitempty"`
	Template    string              `json:"template,omitempty"`
	Version     *int                `json:"version,omitempty"`
	Regions     []string            `json:"regions,omitempty"`
	Consistency DatabaseConsistency `json:"consistency,omitempty"`
}

type TenantTypeDefinition struct {
	Key       string                  `json:"key"`
	Label     string                  `json:"label"`
	Fields    []TenantFieldDefinition `json:"fields,omitempty"`
	Databases []TenantDatabaseSpec    `json:"databases,omitempty"`
}

type TenancySettings struct {
	PersonalDatabases bool                   `json:"personalDatabases"`
	Types             []TenantTypeDefinition `json:"types"`
}

type EnsureTenantRequest struct {
	Type        string            `json:"type"`
	ExternalID  string            `json:"externalId"`
	DisplayName string            `json:"displayName"`
	Attributes  map[string]string `json:"attributes,omitempty"`
}

type TenantInfo struct {
	ID            string            `json:"id"`
	ProjectID     string            `json:"projectId"`
	Type          string            `json:"type"`
	ExternalID    string            `json:"externalId"`
	DisplayName   string            `json:"displayName"`
	Attributes    map[string]string `json:"attributes"`
	CreatedAt     string            `json:"createdAt"`
	DatabaseCount *int64            `json:"databaseCount,omitempty"`
}

type TenantListResponse struct {
	Items      []TenantInfo `json:"items"`
	NextCursor string       `json:"nextCursor,omitempty"`
}

func (r *TenantListResponse) PageCursor() (string, bool) {
	return r.NextCursor, true
}

type TenantDatabaseBinding struct {
	TenantID    string `json:"tenantId"`
	Name        string `json:"name"`
	Environment string `json:"environment"`
	Service     string `json:"service"`
	Template    string `json:"template,omitempty"`
	Version     *int   `json:"version,omitempty"`
	State       string `json:"state"`
}

type TenantListOptions struct {
	Search string
	Type   string
	Limit  *int
	Cursor string
}

func (o *TenantListOptions) apply(q *queryParams) {
	if o == nil {
		return
	}
	q.add("search", o.Search)
	q.add("type", o.Type)
	q.addInt("limit", o.Limit)
	q.add("cursor", o.Cursor)
}

type DatabaseDirectoryOptions struct {
	Search        string
	TenantID      string
	Environment   string
	Service       string
	Limit         *int
	Cursor        string
	AcrossTenants bool
	Template      string
	Version       *int
	State         string
	OnlyRevisions bool
}

func (o *DatabaseDirectoryOptions) apply(q *queryParams) {
	if o == nil {
		return
	}
	q.add("search", o.Search)
	q.add("tenantId", o.TenantID)
	q.add("environment", o.Environment)
	q.add("service", o.Service)
	q.addInt("limit", o.Limit)
	q.add("cursor", o.Cursor)
	if o.AcrossTenants {
		q.add("acrossTenants", "true")
	}
	q.add("template", o.Template)
	q.addInt("version", o.Version)
	q.add("state", o.State)
	if o.OnlyRevisions {
		q.add("onlyRevisions", "true")
	}
}

const (
	DatabaseStorageStateMeasured    = "measured"
	DatabaseStorageStateRemote      = "remote"
	DatabaseStorageStateUnavailable = "unavailable"
	DatabaseStorageStateEmpty       = "empty"
)

type DatabaseDirectoryEntry struct {
	Database          DatabaseInfo `json:"database"`
	Requests          *int64       `json:"requests,omitempty"`
	Errors            *int64       `json:"errors,omitempty"`
	StorageBytes      *int64       `json:"storageBytes,omitempty"`
	Tier              string       `json:"tier,omitempty"`
	TenantDisplayName string       `json:"tenantDisplayName,omitempty"`
	TenantType        string       `json:"tenantType,omitempty"`
	StorageState      string       `json:"storageState,omitempty"`
	ServerErrors      *int64       `json:"serverErrors,omitempty"`
	Revision          string       `json:"revision,omitempty"`
}

type DatabaseDirectoryPage struct {
	Items      []DatabaseDirectoryEntry `json:"items"`
	NextCursor string                   `json:"nextCursor,omitempty"`
	Total      *int64                   `json:"total,omitempty"`
}

func (p *DatabaseDirectoryPage) PageCursor() (string, bool) {
	return p.NextCursor, true
}

type SchemaTemplateRequest struct {
	Name        string                    `json:"name"`
	Version     int                       `json:"version"`
	Collections []CreateCollectionRequest `json:"collections"`
}

type SchemaTemplateInfo struct {
	Name        string                    `json:"name"`
	Version     int                       `json:"version"`
	Collections []CreateCollectionRequest `json:"collections"`
	CreatedAt   string                    `json:"createdAt"`
}

type SchemaTemplateList struct {
	Items      []SchemaTemplateInfo `json:"items"`
	NextCursor string               `json:"nextCursor,omitempty"`
}

func (l *SchemaTemplateList) PageCursor() (string, bool) {
	return l.NextCursor, true
}

type SchemaRolloutRequest struct {
	Template  string   `json:"template"`
	Version   int      `json:"version"`
	Databases []string `json:"databases"`
	Preview   *bool    `json:"preview,omitempty"`
}

type SchemaRolloutItem struct {
	Database string   `json:"database"`
	State    string   `json:"state"`
	Changes  []string `json:"changes"`
	Error    string   `json:"error,omitempty"`
}

type SchemaRolloutResult struct {
	Items []SchemaRolloutItem `json:"items"`
}

type ProvisionedTenantDatabase struct {
	Tenant   TenantInfo   `json:"tenant"`
	Database DatabaseInfo `json:"database"`
}
