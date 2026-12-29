package terrascale

import (
	"encoding/json"
	"time"
)

const DefaultFunctionEnvironment = "production"

type FunctionCodeLanguage string

const (
	FunctionLangJavaScript FunctionCodeLanguage = "javascript"
	FunctionLangCSharp     FunctionCodeLanguage = "csharp"
)

type FunctionTriggerKind string

const (
	FunctionTriggerCall     FunctionTriggerKind = "call"
	FunctionTriggerHTTP     FunctionTriggerKind = "http"
	FunctionTriggerSchedule FunctionTriggerKind = "schedule"
	FunctionTriggerChange   FunctionTriggerKind = "change"
	FunctionTriggerQueue    FunctionTriggerKind = "queue"
	FunctionTriggerJob      FunctionTriggerKind = "job"
	FunctionTriggerTest     FunctionTriggerKind = "test"
)

type FunctionHealth string

const (
	FunctionHealthHealthy  FunctionHealth = "healthy"
	FunctionHealthFailing  FunctionHealth = "failing"
	FunctionHealthPaused   FunctionHealth = "paused"
	FunctionHealthNeverRun FunctionHealth = "never_run"
)

type FunctionInvocationStatus string

const (
	FunctionInvocationOK            FunctionInvocationStatus = "ok"
	FunctionInvocationUserError     FunctionInvocationStatus = "user_error"
	FunctionInvocationFailed        FunctionInvocationStatus = "failed"
	FunctionInvocationLimitExceeded FunctionInvocationStatus = "limit_exceeded"
	FunctionInvocationCancelled     FunctionInvocationStatus = "cancelled"
)

type FunctionBuildOrigin string

const (
	FunctionBuildOriginConsole FunctionBuildOrigin = "console"
	FunctionBuildOriginCLI     FunctionBuildOrigin = "cli"
)

type FunctionPartRole string

const (
	FunctionPartModule     FunctionPartRole = "module"
	FunctionPartDependency FunctionPartRole = "dependency"
	FunctionPartLineMap    FunctionPartRole = "linemap"
	FunctionPartBuildLog   FunctionPartRole = "build_log"
	FunctionPartOther      FunctionPartRole = "other"
)

type FunctionVersionState string

const (
	FunctionVersionPreparing FunctionVersionState = "preparing"
	FunctionVersionReady     FunctionVersionState = "ready"
	FunctionVersionRejected  FunctionVersionState = "rejected"
)

type FunctionHandlerAccess string

const (
	FunctionAccessPrivate  FunctionHandlerAccess = "private"
	FunctionAccessSignedIn FunctionHandlerAccess = "signed_in"
	FunctionAccessPublic   FunctionHandlerAccess = "public"
	FunctionAccessAPIKey   FunctionHandlerAccess = "api_key"
)

type FunctionGrantKind string

const (
	FunctionGrantDatabase FunctionGrantKind = "database"
	FunctionGrantBucket   FunctionGrantKind = "bucket"
	FunctionGrantQueue    FunctionGrantKind = "queue"
	FunctionGrantFunction FunctionGrantKind = "function"
)

type FunctionGrantAccess string

const (
	FunctionGrantRead  FunctionGrantAccess = "read"
	FunctionGrantWrite FunctionGrantAccess = "write"
	FunctionGrantCall  FunctionGrantAccess = "call"
)

type FunctionBuildSeverity string

const (
	FunctionSeverityError   FunctionBuildSeverity = "error"
	FunctionSeverityWarning FunctionBuildSeverity = "warning"
	FunctionSeverityInfo    FunctionBuildSeverity = "info"
)

type FunctionLogLevel string

const (
	FunctionLogDebug FunctionLogLevel = "debug"
	FunctionLogInfo  FunctionLogLevel = "info"
	FunctionLogWarn  FunctionLogLevel = "warn"
	FunctionLogError FunctionLogLevel = "error"
)

type FunctionIssueStatus string

const (
	FunctionIssueOpen     FunctionIssueStatus = "open"
	FunctionIssueResolved FunctionIssueStatus = "resolved"
)

type FunctionMetricsRange string

const (
	FunctionMetricsHour  FunctionMetricsRange = "1h"
	FunctionMetricsDay   FunctionMetricsRange = "24h"
	FunctionMetricsWeek  FunctionMetricsRange = "7d"
	FunctionMetricsMonth FunctionMetricsRange = "30d"
)

type FunctionVersionRef struct {
	ID     string `json:"id"`
	Number int    `json:"number"`
}

type FunctionHandlerRef struct {
	Name    string              `json:"name"`
	Trigger FunctionTriggerKind `json:"trigger"`
}

type FunctionProductionState struct {
	Version     *FunctionVersionRef `json:"version,omitempty"`
	ActivatedAt string              `json:"activatedAt,omitempty"`
}

type FunctionSummary struct {
	Name           string                  `json:"name"`
	Language       FunctionCodeLanguage    `json:"language"`
	CreatedAt      string                  `json:"createdAt"`
	UpdatedAt      string                  `json:"updatedAt"`
	Handlers       []FunctionHandlerRef    `json:"handlers"`
	Production     FunctionProductionState `json:"production"`
	Health         FunctionHealth          `json:"health"`
	Invocations24h int64                   `json:"invocations24h"`
	Errors24h      int64                   `json:"errors24h"`
	DeletedAt      string                  `json:"deletedAt,omitempty"`
}

type FunctionGrant struct {
	Kind   FunctionGrantKind   `json:"kind"`
	Name   string              `json:"name"`
	Access FunctionGrantAccess `json:"access"`
}

type FunctionCandidate struct {
	Version    FunctionVersionRef `json:"version"`
	Percent    int                `json:"percent"`
	HaltedAt   string             `json:"haltedAt,omitempty"`
	HaltReason string             `json:"haltReason,omitempty"`
}

type FunctionHandlerState struct {
	Name       string                   `json:"name"`
	Trigger    FunctionTriggerKind      `json:"trigger"`
	Paused     bool                     `json:"paused"`
	Access     FunctionHandlerAccess    `json:"access"`
	LastRunAt  string                   `json:"lastRunAt,omitempty"`
	LastStatus FunctionInvocationStatus `json:"lastStatus,omitempty"`
	NextRunAt  string                   `json:"nextRunAt,omitempty"`
	LagMs      *int64                   `json:"lagMs,omitempty"`
	LagChanges *int64                   `json:"lagChanges,omitempty"`
	URL        string                   `json:"url,omitempty"`
	CallName   string                   `json:"callName,omitempty"`
}

type FunctionEnvironmentState struct {
	Environment    string                 `json:"environment"`
	Handlers       []FunctionHandlerState `json:"handlers"`
	TriggersPaused bool                   `json:"triggersPaused"`
	Active         *FunctionVersionRef    `json:"active,omitempty"`
	Candidate      *FunctionCandidate     `json:"candidate,omitempty"`
}

type FunctionIssueCount struct {
	Open int `json:"open"`
}

type FunctionDetail struct {
	Name           string                     `json:"name"`
	Language       FunctionCodeLanguage       `json:"language"`
	CreatedAt      string                     `json:"createdAt"`
	UpdatedAt      string                     `json:"updatedAt"`
	Handlers       []FunctionHandlerRef       `json:"handlers"`
	Production     FunctionProductionState    `json:"production"`
	Health         FunctionHealth             `json:"health"`
	Invocations24h int64                      `json:"invocations24h"`
	Errors24h      int64                      `json:"errors24h"`
	Grants         []FunctionGrant            `json:"grants"`
	Environments   []FunctionEnvironmentState `json:"environments"`
	Issues         FunctionIssueCount         `json:"issues"`
	Description    string                     `json:"description,omitempty"`
	LastFailure    *FunctionInvocationSummary `json:"lastFailure,omitempty"`
	DeletedAt      string                     `json:"deletedAt,omitempty"`
}

type FunctionActor struct {
	Kind  string `json:"kind"`
	ID    string `json:"id"`
	Label string `json:"label"`
}

type FunctionSchemaMismatch struct {
	Database     string `json:"database"`
	BuiltAgainst int    `json:"builtAgainst"`
	Current      int    `json:"current"`
}

type FunctionVersionSummary struct {
	ID             string                   `json:"id"`
	Number         int                      `json:"number"`
	State          FunctionVersionState     `json:"state"`
	CreatedAt      string                   `json:"createdAt"`
	CreatedBy      FunctionActor            `json:"createdBy"`
	Language       FunctionCodeLanguage     `json:"language"`
	SizeBytes      int64                    `json:"sizeBytes"`
	Origin         FunctionBuildOrigin      `json:"origin"`
	HasSources     bool                     `json:"hasSources"`
	ActiveIn       []string                 `json:"activeIn"`
	CandidateIn    []string                 `json:"candidateIn"`
	Message        string                   `json:"message,omitempty"`
	SchemaMismatch []FunctionSchemaMismatch `json:"schemaMismatch,omitempty"`
}

type FunctionVersionPart struct {
	Name      string           `json:"name"`
	Role      FunctionPartRole `json:"role"`
	SizeBytes int64            `json:"sizeBytes"`
	Sha256    string           `json:"sha256"`
	MediaType string           `json:"mediaType"`
}

type FunctionBuildRecord struct {
	Origin       FunctionBuildOrigin `json:"origin"`
	Toolchain    map[string]string   `json:"toolchain"`
	InputDigest  string              `json:"inputDigest"`
	OutputDigest string              `json:"outputDigest"`
	BuiltAt      string              `json:"builtAt"`
	CLIVersion   string              `json:"cliVersion,omitempty"`
}

type FunctionBuildDiagnostic struct {
	Severity FunctionBuildSeverity `json:"severity"`
	Code     string                `json:"code"`
	Message  string                `json:"message"`
	File     string                `json:"file,omitempty"`
	Line     *int                  `json:"line,omitempty"`
	Column   *int                  `json:"column,omitempty"`
}

type FunctionVersionDetail struct {
	ID             string                    `json:"id"`
	Number         int                       `json:"number"`
	State          FunctionVersionState      `json:"state"`
	CreatedAt      string                    `json:"createdAt"`
	CreatedBy      FunctionActor             `json:"createdBy"`
	Language       FunctionCodeLanguage      `json:"language"`
	SizeBytes      int64                     `json:"sizeBytes"`
	Origin         FunctionBuildOrigin       `json:"origin"`
	HasSources     bool                      `json:"hasSources"`
	ActiveIn       []string                  `json:"activeIn"`
	CandidateIn    []string                  `json:"candidateIn"`
	Diagnostics    []FunctionBuildDiagnostic `json:"diagnostics"`
	Manifest       json.RawMessage           `json:"manifest"`
	Parts          []FunctionVersionPart     `json:"parts"`
	Build          FunctionBuildRecord       `json:"build"`
	Message        string                    `json:"message,omitempty"`
	SchemaMismatch []FunctionSchemaMismatch  `json:"schemaMismatch,omitempty"`
}

type FunctionSourceEntry struct {
	Path string `json:"path"`
	Text string `json:"text"`
}

type FunctionSources struct {
	Files []FunctionSourceEntry `json:"files"`
}

type FunctionInvocationSummary struct {
	ID              string                   `json:"id"`
	Function        string                   `json:"function"`
	Handler         string                   `json:"handler"`
	Version         FunctionVersionRef       `json:"version"`
	Environment     string                   `json:"environment"`
	Trigger         FunctionTriggerKind      `json:"trigger"`
	Attempt         int                      `json:"attempt"`
	Status          FunctionInvocationStatus `json:"status"`
	StartedAt       string                   `json:"startedAt"`
	WallMs          int64                    `json:"wallMs"`
	CpuMs           int64                    `json:"cpuMs"`
	PeakMemoryBytes int64                    `json:"peakMemoryBytes"`
	HostCalls       int                      `json:"hostCalls"`
	DeliveryID      string                   `json:"deliveryId,omitempty"`
	ErrorMessage    string                   `json:"errorMessage,omitempty"`
}

type FunctionLogEntry struct {
	At      string           `json:"at"`
	Level   FunctionLogLevel `json:"level"`
	Message string           `json:"message"`
	Fields  json.RawMessage  `json:"fields,omitempty"`
	File    string           `json:"file,omitempty"`
	Line    *int             `json:"line,omitempty"`
}

type FunctionTimelineEntry struct {
	Capability  string `json:"capability"`
	Target      string `json:"target"`
	Outcome     string `json:"outcome"`
	StartedAtMs int64  `json:"startedAtMs"`
	DurationMs  int64  `json:"durationMs"`
}

type FunctionErrorFrame struct {
	IsUserCode bool   `json:"isUserCode"`
	Function   string `json:"function,omitempty"`
	File       string `json:"file,omitempty"`
	Line       *int   `json:"line,omitempty"`
	Column     *int   `json:"column,omitempty"`
}

type FunctionError struct {
	Type    string               `json:"type"`
	Message string               `json:"message"`
	Frames  []FunctionErrorFrame `json:"frames"`
}

type FunctionInvocationUsage struct {
	ReadUnits   int64 `json:"readUnits"`
	WriteUnits  int64 `json:"writeUnits"`
	EgressBytes int64 `json:"egressBytes"`
}

type FunctionInvocationDetail struct {
	ID              string                   `json:"id"`
	Function        string                   `json:"function"`
	Handler         string                   `json:"handler"`
	Version         FunctionVersionRef       `json:"version"`
	Environment     string                   `json:"environment"`
	Trigger         FunctionTriggerKind      `json:"trigger"`
	Attempt         int                      `json:"attempt"`
	Status          FunctionInvocationStatus `json:"status"`
	StartedAt       string                   `json:"startedAt"`
	WallMs          int64                    `json:"wallMs"`
	CpuMs           int64                    `json:"cpuMs"`
	PeakMemoryBytes int64                    `json:"peakMemoryBytes"`
	HostCalls       int                      `json:"hostCalls"`
	Event           json.RawMessage          `json:"event"`
	Truncated       bool                     `json:"truncated"`
	Logs            []FunctionLogEntry       `json:"logs"`
	Timeline        []FunctionTimelineEntry  `json:"timeline"`
	Usage           FunctionInvocationUsage  `json:"usage"`
	Output          json.RawMessage          `json:"output,omitempty"`
	Error           *FunctionError           `json:"error,omitempty"`
	DeliveryID      string                   `json:"deliveryId,omitempty"`
	ErrorMessage    string                   `json:"errorMessage,omitempty"`
}

type FunctionBreakdownItem struct {
	Key         string `json:"key"`
	Invocations int64  `json:"invocations"`
	Errors      int64  `json:"errors"`
}

type FunctionMetricsSeries struct {
	Invocations [][]int64 `json:"invocations"`
	Errors      [][]int64 `json:"errors"`
	P50Ms       [][]int64 `json:"p50Ms"`
	P95Ms       [][]int64 `json:"p95Ms"`
	CpuMs       [][]int64 `json:"cpuMs"`
}

type FunctionMetricsTotals struct {
	Invocations int64 `json:"invocations"`
	Errors      int64 `json:"errors"`
	P95Ms       int64 `json:"p95Ms"`
	DeadLetters int64 `json:"deadLetters"`
}

type FunctionMetricsBreakdown struct {
	Version []FunctionBreakdownItem `json:"version"`
	Handler []FunctionBreakdownItem `json:"handler"`
	Trigger []FunctionBreakdownItem `json:"trigger"`
}

type FunctionMetrics struct {
	Range     FunctionMetricsRange     `json:"range"`
	BucketMs  int64                    `json:"bucketMs"`
	Series    FunctionMetricsSeries    `json:"series"`
	Totals    FunctionMetricsTotals    `json:"totals"`
	Breakdown FunctionMetricsBreakdown `json:"breakdown"`
}

type FunctionTopFrame struct {
	Function string `json:"function,omitempty"`
	File     string `json:"file,omitempty"`
	Line     *int   `json:"line,omitempty"`
}

type FunctionIssue struct {
	ID          string              `json:"id"`
	Type        string              `json:"type"`
	Message     string              `json:"message"`
	FirstSeenAt string              `json:"firstSeenAt"`
	LastSeenAt  string              `json:"lastSeenAt"`
	Count       int64               `json:"count"`
	Versions    []int               `json:"versions"`
	Status      FunctionIssueStatus `json:"status"`
	TopFrame    *FunctionTopFrame   `json:"topFrame,omitempty"`
}

type FunctionEnvironmentSettings struct {
	Databases         map[string]string `json:"databases"`
	Values            map[string]string `json:"values,omitempty"`
	AllowInsecureHTTP *bool             `json:"allowInsecureHttp,omitempty"`
}

type FunctionEnvironmentInfo struct {
	Name      string                      `json:"name"`
	CreatedAt string                      `json:"createdAt"`
	Settings  FunctionEnvironmentSettings `json:"settings"`
	Functions int                         `json:"functions"`
	Secrets   int                         `json:"secrets"`
}

type FunctionSecret struct {
	Name        string   `json:"name"`
	Environment string   `json:"environment"`
	UpdatedAt   string   `json:"updatedAt"`
	UpdatedBy   string   `json:"updatedBy"`
	UsedBy      []string `json:"usedBy"`
	LastReadAt  string   `json:"lastReadAt,omitempty"`
}

type FunctionTestResult struct {
	Invocation FunctionInvocationDetail `json:"invocation"`
	RolledBack bool                     `json:"rolledBack"`
}

type FunctionDeletedName struct {
	Name        string `json:"name"`
	Deleted     bool   `json:"deleted"`
	Environment string `json:"environment,omitempty"`
}

type CreateFunctionRequest struct {
	Name     string               `json:"name"`
	Language FunctionCodeLanguage `json:"language"`
}

type UpdateFunctionRequest struct {
	Grants      []FunctionGrant `json:"grants,omitempty"`
	Description *string         `json:"description,omitempty"`
}

type ActivateFunctionVersionRequest struct {
	Version string `json:"version"`
	Reason  string `json:"reason,omitempty"`
}

type FunctionCandidateRequest struct {
	Version string `json:"version"`
	Percent int    `json:"percent"`
}

type FunctionTriggerPause struct {
	ID     string `json:"id"`
	Paused bool   `json:"paused"`
}

type UpdateFunctionEnvironmentRequest struct {
	Candidate      *FunctionCandidateRequest    `json:"candidate,omitempty"`
	EndCandidate   *bool                        `json:"endCandidate,omitempty"`
	TriggersPaused *bool                        `json:"triggersPaused,omitempty"`
	Triggers       []FunctionTriggerPause       `json:"triggers,omitempty"`
	Settings       *FunctionEnvironmentSettings `json:"settings,omitempty"`
}

type TestFunctionRequest struct {
	Event       json.RawMessage `json:"event"`
	DryRun      *bool           `json:"dryRun,omitempty"`
	Environment string          `json:"environment,omitempty"`
	Version     string          `json:"version,omitempty"`
}

type CreateFunctionEnvironmentRequest struct {
	Name string `json:"name"`
}

type UpdateFunctionEnvironmentSettingsRequest struct {
	Settings FunctionEnvironmentSettings `json:"settings"`
}

type PutFunctionSecretRequest struct {
	Value string `json:"value"`
}

type FunctionUploadPart struct {
	Name      string
	Role      FunctionPartRole
	Bytes     []byte
	MediaType string
}

type FunctionVersionUpload struct {
	Manifest []byte
	Build    []FunctionUploadPart
	Sources  []byte
	Message  string
}

type FunctionListOptions struct {
	Health         FunctionHealth
	Trigger        FunctionTriggerKind
	Query          string
	Database       string
	IncludeDeleted bool
	Cursor         string
	Limit          int
}

type FunctionInvocationListOptions struct {
	Environment string
	Status      FunctionInvocationStatus
	Trigger     FunctionTriggerKind
	Handler     string
	Version     *int
	From        time.Time
	To          time.Time
	Cursor      string
	Limit       int
}

type FunctionMetricsOptions struct {
	Range       FunctionMetricsRange
	Environment string
	Handler     string
	Version     *int
}
