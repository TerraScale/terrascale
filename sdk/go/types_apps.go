package terrascale

type AppDatabase struct {
	Name     string `json:"name"`
	ID       string `json:"id"`
	ReadOnly bool   `json:"readOnly"`
}

type AppReleaseTimings struct {
	BuildMs     *int64  `json:"buildMs,omitempty"`
	UploadMs    *int64  `json:"uploadMs,omitempty"`
	ActivateMs  int64   `json:"activateMs"`
	TotalMs     int64   `json:"totalMs"`
	BuildCached *bool   `json:"buildCached,omitempty"`
	Commit      *string `json:"commit,omitempty"`
	Branch      *string `json:"branch,omitempty"`
}

type AppRelease struct {
	Version   string             `json:"version"`
	CreatedAt string             `json:"createdAt"`
	Bytes     int                `json:"bytes"`
	Database  *AppDatabase       `json:"database,omitempty"`
	Timings   *AppReleaseTimings `json:"timings,omitempty"`
}

type HostedAppInfo struct {
	ProjectID string       `json:"projectId"`
	Name      string       `json:"name"`
	URL       string       `json:"url"`
	Version   string       `json:"version"`
	UpdatedAt string       `json:"updatedAt"`
	Releases  []AppRelease `json:"releases"`
}

type HostedAppList struct {
	Items []HostedAppInfo `json:"items"`
}

type RollbackAppRequest struct {
	Version         string `json:"version,omitempty"`
	ExpectedVersion string `json:"expectedVersion,omitempty"`
}

type InvokeAppRequest struct {
	Path            string `json:"path"`
	Body            string `json:"body"`
	ExpectedVersion string `json:"expectedVersion,omitempty"`
}

type InvokeAppResponse struct {
	Status  int    `json:"status"`
	Body    string `json:"body"`
	Format  string `json:"format"`
	Version string `json:"version"`
}

type AddAppDomainRequest struct {
	Host string `json:"host"`
	Path string `json:"path"`
	App  string `json:"app"`
}
