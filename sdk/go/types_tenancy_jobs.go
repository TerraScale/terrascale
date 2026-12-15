package terrascale

type PersonalDatabaseOptions struct {
	Name        string
	Environment string
	Service     string
}

func (o *PersonalDatabaseOptions) apply(q *queryParams) {
	name, environment, service := "main", "production", "app"
	if o != nil {
		name = orDefault(o.Name, name)
		environment = orDefault(o.Environment, environment)
		service = orDefault(o.Service, service)
	}
	q.add("name", name)
	q.add("environment", environment)
	q.add("service", service)
}

func orDefault(value, fallback string) string {
	if value == "" {
		return fallback
	}
	return value
}

type ProvisioningIssue struct {
	ID            string `json:"id"`
	TenantID      string `json:"tenantId"`
	DisplayName   string `json:"displayName"`
	State         string `json:"state"`
	Reason        string `json:"reason"`
	Attempts      int    `json:"attempts"`
	NextAttemptAt string `json:"nextAttemptAt"`
}

type ProvisioningIssuePage struct {
	Items      []ProvisioningIssue `json:"items"`
	NextCursor string              `json:"nextCursor,omitempty"`
}

func (p *ProvisioningIssuePage) PageCursor() (string, bool) {
	return p.NextCursor, true
}

type SchemaRolloutJobRequest struct {
	Template    string `json:"template"`
	Version     int    `json:"version"`
	Environment string `json:"environment,omitempty"`
	Service     string `json:"service,omitempty"`
	Name        string `json:"name,omitempty"`
	FromVersion *int   `json:"fromVersion,omitempty"`
	Preview     *bool  `json:"preview,omitempty"`
}

type SchemaRolloutJob struct {
	ID        string                  `json:"id"`
	Selector  SchemaRolloutJobRequest `json:"selector"`
	State     string                  `json:"state"`
	Processed int64                   `json:"processed"`
	Applied   int64                   `json:"applied"`
	Pending   int64                   `json:"pending"`
	Blocked   int64                   `json:"blocked"`
	Failed    int64                   `json:"failed"`
	CreatedAt string                  `json:"createdAt"`
	Message   string                  `json:"message,omitempty"`
}

type SchemaRolloutJobPage struct {
	Items      []SchemaRolloutJob `json:"items"`
	NextCursor string             `json:"nextCursor,omitempty"`
}

func (p *SchemaRolloutJobPage) PageCursor() (string, bool) {
	return p.NextCursor, true
}

type SchemaRolloutJobAction string

const (
	SchemaRolloutJobPause  SchemaRolloutJobAction = "pause"
	SchemaRolloutJobResume SchemaRolloutJobAction = "resume"
	SchemaRolloutJobRetry  SchemaRolloutJobAction = "retry"
)

const (
	SchemaRolloutJobQueued    = "queued"
	SchemaRolloutJobRunning   = "running"
	SchemaRolloutJobPaused    = "paused"
	SchemaRolloutJobCompleted = "completed"
	SchemaRolloutJobFailed    = "failed"
)

const MaxResolveDatabases = 32

const (
	CodePersonalDatabasesDisabled = "personal_databases_disabled"
	CodePersonalDatabaseBlocked   = "personal_database_blocked"
	CodePersonalDatabasePending   = "personal_database_pending"
)

type DatabaseHandlesRequest struct {
	Names []string `json:"names"`
}
