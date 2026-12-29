package terrascale

type DirectoryViewFilter struct {
	Search      string `json:"search,omitempty"`
	TenantID    string `json:"tenantId,omitempty"`
	Environment string `json:"environment,omitempty"`
	Service     string `json:"service,omitempty"`
}

type DirectoryView struct {
	ID        string              `json:"id"`
	ProjectID string              `json:"projectId"`
	Name      string              `json:"name"`
	Filter    DirectoryViewFilter `json:"filter"`
	CreatedBy string              `json:"createdBy"`
	CreatedAt string              `json:"createdAt"`
	UpdatedAt string              `json:"updatedAt"`
}

type DatabaseCapacity struct {
	Used     *int64 `json:"used"`
	Limit    *int64 `json:"limit"`
	Standard *int64 `json:"standard,omitempty"`
	Tenant   *int64 `json:"tenant,omitempty"`
	People   *int64 `json:"people,omitempty"`
	Personal *int64 `json:"personal,omitempty"`
	Tenants  *int64 `json:"tenants,omitempty"`
}

type DirectoryViewList struct {
	Items         []DirectoryView `json:"items"`
	DefaultViewID *string         `json:"defaultViewId"`
}

type SaveDirectoryViewRequest struct {
	Name   string               `json:"name"`
	Filter *DirectoryViewFilter `json:"filter,omitempty"`
}

type SetDefaultDirectoryViewRequest struct {
	ViewID string `json:"viewId"`
}

type DirectoryViewDefault struct {
	ProjectID string  `json:"projectId"`
	ViewID    *string `json:"viewId"`
}

type DatabasePin struct {
	Database string `json:"database"`
	PinnedAt string `json:"pinnedAt"`
}

type RecentDatabase struct {
	Database   string `json:"database"`
	SelectedAt string `json:"selectedAt"`
}

type DashboardPreferenceState struct {
	ProjectID string               `json:"projectId"`
	Pins      []DatabasePin        `json:"pins"`
	Recents   []RecentDatabase     `json:"recents"`
	Filter    *DirectoryViewFilter `json:"filter"`
}

type RecordRecentDatabaseRequest struct {
	Database string `json:"database"`
}
