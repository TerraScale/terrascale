package terrascale

type ProjectRole string

const (
	ProjectRoleOwner  ProjectRole = "owner"
	ProjectRoleAdmin  ProjectRole = "admin"
	ProjectRoleMember ProjectRole = "member"
	ProjectRoleViewer ProjectRole = "viewer"
)

type AssignableProjectRole = ProjectRole

type ApiKeyScope string

const (
	ApiKeyScopeRead              ApiKeyScope = "read"
	ApiKeyScopeWrite             ApiKeyScope = "write"
	ApiKeyScopeAdmin             ApiKeyScope = "admin"
	ApiKeyScopeDbRead            ApiKeyScope = "db:read"
	ApiKeyScopeDbWrite           ApiKeyScope = "db:write"
	ApiKeyScopeDbAdmin           ApiKeyScope = "db:admin"
	ApiKeyScopeBackupsManage     ApiKeyScope = "backups:manage"
	ApiKeyScopeFnRead            ApiKeyScope = "fn:read"
	ApiKeyScopeFnInvoke          ApiKeyScope = "fn:invoke"
	ApiKeyScopeFnDeploy          ApiKeyScope = "fn:deploy"
	ApiKeyScopeFnLogs            ApiKeyScope = "fn:logs"
	ApiKeyScopeFunctionsRead     ApiKeyScope = "functions:read"
	ApiKeyScopeFunctionsInvoke   ApiKeyScope = "functions:invoke"
	ApiKeyScopeFunctionsDeploy   ApiKeyScope = "functions:deploy"
	ApiKeyScopeFunctionsLogs     ApiKeyScope = "functions:logs"
	ApiKeyScopeFunctionsSecrets  ApiKeyScope = "functions:secrets"
	ApiKeyScopeFunctionsManage   ApiKeyScope = "functions:manage"
	ApiKeyScopeFilesRead         ApiKeyScope = "files:read"
	ApiKeyScopeFilesWrite        ApiKeyScope = "files:write"
	ApiKeyScopeFilesAdmin        ApiKeyScope = "files:admin"
	ApiKeyScopeLiveSubscribe     ApiKeyScope = "live:subscribe"
	ApiKeyScopeWebhooksManage    ApiKeyScope = "webhooks:manage"
	ApiKeyScopeTenancyManage     ApiKeyScope = "tenancy:manage"
	ApiKeyScopeMetricsRead       ApiKeyScope = "metrics:read"
	ApiKeyScopeAuditRead         ApiKeyScope = "audit:read"
	ApiKeyScopeAuthUsersRead     ApiKeyScope = "auth:users:read"
	ApiKeyScopeAuthUsersWrite    ApiKeyScope = "auth:users:write"
	ApiKeyScopeAuthClientsManage ApiKeyScope = "auth:clients:manage"
)

const (
	InheritedAccessKindApiKey       = "api_key"
	InheritedAccessKindOAuthClient  = "oauth_client"
	InheritedAccessKindWebhook      = "webhook"
	InheritedAccessKindMember       = "member"
	InheritedAccessKindInvite       = "invite"
	InheritedAccessKindSignInClient = "app_auth_client"
	InheritedAccessKindCustomDomain = "custom_domain"
)

const (
	ProjectTransferStatePending   = "pending"
	ProjectTransferStateAccepting = "accepting"
	ProjectTransferStateScheduled = "scheduled"
	ProjectTransferStateCompleted = "completed"
	ProjectTransferStateCancelled = "cancelled"
	ProjectTransferStateDeclined  = "declined"
	ProjectTransferStateExpired   = "expired"
)

func (a AccountSummary) IsPastDue() bool {
	return a.SubscriptionStatus == "past_due" || a.SubscriptionStatus == "unpaid"
}

func (a AccountSummary) IsPaymentIncomplete() bool {
	return a.SubscriptionStatus == "incomplete"
}

type ProjectInfo struct {
	ID         string      `json:"id"`
	Name       string      `json:"name"`
	OwnerID    string      `json:"ownerId"`
	CreatedAt  string      `json:"createdAt"`
	Role       ProjectRole `json:"role,omitempty"`
	IsPersonal bool        `json:"isPersonal,omitempty"`
	IsPlatform bool        `json:"isPlatform,omitempty"`
}

type UpdateProjectRequest struct {
	Name string `json:"name"`
}

type ApiKeyInfo struct {
	ID               string         `json:"id"`
	ProjectID        string         `json:"projectId"`
	Name             string         `json:"name"`
	Prefix           string         `json:"prefix"`
	CreatedAt        string         `json:"createdAt"`
	Scopes           []ApiKeyScope  `json:"scopes,omitempty"`
	ExpiresAt        string         `json:"expiresAt,omitempty"`
	LastUsedAt       string         `json:"lastUsedAt,omitempty"`
	LegacyFullAccess bool           `json:"legacyFullAccess,omitempty"`
	Tenants          *ApiKeyTenants `json:"tenants,omitempty"`
	ProjectDatabases *bool          `json:"projectDatabases,omitempty"`
	TenantTokens     bool           `json:"tenantTokens,omitempty"`
}

type CreatedApiKeyResponse struct {
	Key    ApiKeyInfo `json:"key"`
	Secret string     `json:"secret"`
}

type DatabaseConsistency string

const (
	ConsistencyEventual DatabaseConsistency = "eventual"
	ConsistencyRegional DatabaseConsistency = "regional"
	ConsistencyStrong   DatabaseConsistency = "strong"
)

type CreateDatabaseOptions struct {
	Regions     []string            `json:"regions,omitempty"`
	Consistency DatabaseConsistency `json:"consistency,omitempty"`
}

type DatabaseInfo struct {
	ID          string                 `json:"id"`
	ProjectID   string                 `json:"projectId"`
	Name        string                 `json:"name"`
	CreatedAt   string                 `json:"createdAt"`
	IsPlatform  bool                   `json:"isPlatform,omitempty"`
	Regions     []string               `json:"regions,omitempty"`
	Tenant      *TenantDatabaseBinding `json:"tenant,omitempty"`
	Consistency DatabaseConsistency    `json:"consistency,omitempty"`
}

type DatabaseDetails struct {
	Tenant          *TenantDatabaseBinding `json:"tenant,omitempty"`
	ID              string                 `json:"id"`
	ProjectID       string                 `json:"projectId"`
	Name            string                 `json:"name"`
	CreatedAt       string                 `json:"createdAt"`
	CollectionCount int64                  `json:"collectionCount"`
	Tier            string                 `json:"tier"`
	Hot             bool                   `json:"hot"`
	LocalBytes      int64                  `json:"localBytes"`
	LastSeq         int64                  `json:"lastSeq"`
	MaxHLC          int64                  `json:"maxHlc"`
	RestoreEpoch    int64                  `json:"restoreEpoch"`
	Consistency     DatabaseConsistency    `json:"consistency,omitempty"`
	Regions         []string               `json:"regions,omitempty"`
}

type ProjectMemberInfo struct {
	UserID    string      `json:"userId"`
	Email     string      `json:"email"`
	Name      string      `json:"name"`
	Role      ProjectRole `json:"role"`
	JoinedAt  string      `json:"joinedAt"`
	InvitedBy string      `json:"invitedBy,omitempty"`
}

type ProjectInviteInfo struct {
	ID        string                `json:"id"`
	ProjectID string                `json:"projectId"`
	Email     string                `json:"email"`
	Role      AssignableProjectRole `json:"role"`
	InvitedBy string                `json:"invitedBy"`
	ExpiresAt string                `json:"expiresAt"`
	CreatedAt string                `json:"createdAt"`
}

type ProjectMembersResponse struct {
	Members []ProjectMemberInfo `json:"members"`
	Invites []ProjectInviteInfo `json:"invites"`
}

type CreatedProjectInviteResponse struct {
	Invite      ProjectInviteInfo `json:"invite"`
	Token       string            `json:"token"`
	AcceptURL   string            `json:"acceptUrl"`
	EmailQueued bool              `json:"emailQueued,omitempty"`
}

type AcceptedProjectInviteResponse struct {
	ProjectID string                `json:"projectId"`
	Role      AssignableProjectRole `json:"role"`
}

type ProjectInvitePreview struct {
	ProjectName string                `json:"projectName"`
	Role        AssignableProjectRole `json:"role"`
	ExpiresAt   string                `json:"expiresAt"`
}

type ProjectMemberRoleResponse struct {
	ProjectID string                `json:"projectId"`
	UserID    string                `json:"userId"`
	Role      AssignableProjectRole `json:"role"`
}

type MemberCreatedCredentials struct {
	ApiKeys      int `json:"apiKeys"`
	Webhooks     int `json:"webhooks"`
	OAuthClients int `json:"oauthClients"`
}

type MemberRevokedCredentials struct {
	ApiKeys      int `json:"apiKeys"`
	Webhooks     int `json:"webhooks"`
	OAuthClients int `json:"oauthClients"`
}

type MemberCredentialEntry struct {
	Kind string `json:"kind"`
	ID   string `json:"id"`
	Name string `json:"name"`
}

type RemovedProjectMemberResponse struct {
	Removed            bool                     `json:"removed"`
	UserID             string                   `json:"userId"`
	CreatedCredentials MemberCreatedCredentials `json:"createdCredentials"`
	RevokedCredentials MemberRevokedCredentials `json:"revokedCredentials"`
	Revoked            []MemberCredentialEntry  `json:"revoked"`
	Kept               []MemberCredentialEntry  `json:"kept"`
}

type RemoveMemberOptions struct {
	RevokeCreated bool
}

type AuditActorType string

const (
	AuditActorUser   AuditActorType = "user"
	AuditActorAPIKey AuditActorType = "api_key"
	AuditActorSystem AuditActorType = "system"
)

type AuditLogEntry struct {
	ID         string            `json:"id"`
	ProjectID  string            `json:"projectId"`
	ActorType  AuditActorType    `json:"actorType"`
	ActorID    string            `json:"actorId"`
	ActorLabel string            `json:"actorLabel"`
	Action     string            `json:"action"`
	TargetType string            `json:"targetType"`
	TargetID   string            `json:"targetId"`
	CreatedAt  string            `json:"createdAt"`
	Metadata   map[string]string `json:"metadata,omitempty"`
	IPAddress  string            `json:"ipAddress,omitempty"`
}

type AnalyticsRange string

const (
	AnalyticsRange1h  AnalyticsRange = "1h"
	AnalyticsRange24h AnalyticsRange = "24h"
	AnalyticsRange7d  AnalyticsRange = "7d"
	AnalyticsRange30d AnalyticsRange = "30d"
)

type LatencySummary struct {
	P50     float64  `json:"p50"`
	P95     float64  `json:"p95"`
	P99     float64  `json:"p99"`
	Avg     float64  `json:"avg"`
	MaxMs   *float64 `json:"maxMs,omitempty"`
	Samples *int64   `json:"samples,omitempty"`
}

type AnalyticsTotals struct {
	Requests     int64          `json:"requests"`
	Status2xx    int64          `json:"status2xx"`
	Status4xx    int64          `json:"status4xx"`
	Status5xx    int64          `json:"status5xx"`
	ErrorRate    float64        `json:"errorRate"`
	BytesIn      int64          `json:"bytesIn"`
	BytesOut     int64          `json:"bytesOut"`
	LatencyMs    LatencySummary `json:"latencyMs"`
	ClientClosed *int64         `json:"clientClosed,omitempty"`
}

type AnalyticsBucket struct {
	BucketStart    string  `json:"bucketStart"`
	Requests       int64   `json:"requests"`
	Errors         int64   `json:"errors"`
	BytesIn        int64   `json:"bytesIn"`
	BytesOut       int64   `json:"bytesOut"`
	P50Ms          float64 `json:"p50Ms"`
	P95Ms          float64 `json:"p95Ms"`
	P99Ms          float64 `json:"p99Ms"`
	Status2xx      *int64  `json:"status2xx,omitempty"`
	Status4xx      *int64  `json:"status4xx,omitempty"`
	Status5xx      *int64  `json:"status5xx,omitempty"`
	ClientClosed   *int64  `json:"clientClosed,omitempty"`
	LatencySamples *int64  `json:"latencySamples,omitempty"`
}

type AnalyticsEndpointStat struct {
	EndpointGroup  string  `json:"endpointGroup"`
	Requests       int64   `json:"requests"`
	Errors         int64   `json:"errors"`
	P95Ms          float64 `json:"p95Ms"`
	BytesOut       int64   `json:"bytesOut"`
	LatencySamples *int64  `json:"latencySamples,omitempty"`
	AvgMs          float64 `json:"avgMs,omitempty"`
}

const (
	AnalyticsRouteKindRoute             = "route"
	AnalyticsRouteKindUnknownAddress    = "unknown_address"
	AnalyticsRouteKindUnsupportedMethod = "unsupported_method"
	AnalyticsRouteKindNotRecorded       = "not_recorded"
	AnalyticsRouteKindRetired           = "retired"
	AnalyticsRouteKindSummarized        = "summarized"
)

type AnalyticsRouteStat struct {
	Kind           string  `json:"kind"`
	Name           string  `json:"name"`
	Method         *string `json:"method,omitempty"`
	Route          *string `json:"route,omitempty"`
	Area           *string `json:"area,omitempty"`
	EndpointGroup  string  `json:"endpointGroup"`
	Requests       int64   `json:"requests"`
	Errors         int64   `json:"errors"`
	P95Ms          float64 `json:"p95Ms"`
	AvgMs          float64 `json:"avgMs"`
	LatencySamples int64   `json:"latencySamples"`
	BytesOut       int64   `json:"bytesOut"`
	RecordedFrom   *string `json:"recordedFrom,omitempty"`
}

type AnalyticsStorage struct {
	HotDBBytes  int64 `json:"hotDbBytes"`
	ColdDBBytes int64 `json:"coldDbBytes"`
	BlobBytes   int64 `json:"blobBytes"`
	TotalBytes  int64 `json:"totalBytes"`
}

type AnalyticsNodeCoverage struct {
	Node   string `json:"node"`
	Region string `json:"region"`
}

type AnalyticsMissingNode struct {
	Node   string `json:"node"`
	Region string `json:"region"`
	Since  string `json:"since"`
	Reason string `json:"reason"`
}

type AnalyticsCoverage struct {
	Complete bool                    `json:"complete"`
	Nodes    []AnalyticsNodeCoverage `json:"nodes"`
	Missing  []AnalyticsMissingNode  `json:"missing"`
}

type ProjectAnalytics struct {
	ProjectID string                  `json:"projectId"`
	Range     AnalyticsRange          `json:"range"`
	Database  *string                 `json:"database,omitempty"`
	Totals    AnalyticsTotals         `json:"totals"`
	Series    []AnalyticsBucket       `json:"series"`
	Endpoints []AnalyticsEndpointStat `json:"endpoints"`
	Routes    []AnalyticsRouteStat    `json:"routes,omitempty"`
	Storage   AnalyticsStorage        `json:"storage"`
	Coverage  *AnalyticsCoverage      `json:"coverage,omitempty"`
}

type MetricsSummary struct {
	ProjectID      string             `json:"projectId"`
	Range          AnalyticsRange     `json:"range"`
	Requests       int64              `json:"requests"`
	Errors         int64              `json:"errors"`
	ErrorRate      float64            `json:"errorRate"`
	P50Ms          float64            `json:"p50Ms"`
	P95Ms          float64            `json:"p95Ms"`
	P99Ms          float64            `json:"p99Ms"`
	BytesIn        int64              `json:"bytesIn"`
	BytesOut       int64              `json:"bytesOut"`
	HotDBBytes     int64              `json:"hotDbBytes"`
	ColdDBBytes    int64              `json:"coldDbBytes"`
	BlobBytes      int64              `json:"blobBytes"`
	Coverage       *AnalyticsCoverage `json:"coverage,omitempty"`
	ClientClosed   *int64             `json:"clientClosed,omitempty"`
	LatencySamples *int64             `json:"latencySamples,omitempty"`
}

type HealthResponse struct {
	Status  string `json:"status"`
	Region  string `json:"region"`
	Node    string `json:"node"`
	Limited bool   `json:"limited,omitempty"`
}

type RegionStatus string

const (
	RegionHealthy     RegionStatus = "healthy"
	RegionUnreachable RegionStatus = "unreachable"
	RegionPending     RegionStatus = "pending"
)

type ReplicationTransport struct {
	RoundTripP50Ms float64  `json:"roundTripP50Ms"`
	RoundTripP95Ms float64  `json:"roundTripP95Ms"`
	Samples        int64    `json:"samples"`
	WindowSeconds  int64    `json:"windowSeconds"`
	ClockOffsetMs  *float64 `json:"clockOffsetMs,omitempty"`
}

type ReplicationLag struct {
	P50Ms         float64               `json:"p50Ms"`
	P95Ms         float64               `json:"p95Ms"`
	LastMs        float64               `json:"lastMs"`
	Samples       int64                 `json:"samples"`
	WindowSeconds int64                 `json:"windowSeconds"`
	BehindMs      *float64              `json:"behindMs,omitempty"`
	Transport     *ReplicationTransport `json:"transport,omitempty"`
}

type RegionPeer struct {
	Region      string          `json:"region"`
	Name        string          `json:"name"`
	URL         string          `json:"url"`
	Status      RegionStatus    `json:"status"`
	Replication *ReplicationLag `json:"replication,omitempty"`
}

type DiscoveryEndpoints struct {
	Auth                string `json:"auth"`
	OAuth               string `json:"oAuth"`
	OIDCConfiguration   string `json:"oidcConfiguration"`
	OpenIDConfiguration string `json:"openidConfiguration,omitempty"`
	JWKS                string `json:"jwks"`
	Projects            string `json:"projects"`
	Billing             string `json:"billing"`
	Discovery           string `json:"discovery"`
	Regions             string `json:"regions"`
	Docs                string `json:"docs"`
	OpenAPI             string `json:"openApi"`
}

type OpenIdConfiguration struct {
	Issuer                                 string   `json:"issuer"`
	AuthorizationEndpoint                  string   `json:"authorization_endpoint"`
	TokenEndpoint                          string   `json:"token_endpoint"`
	UserinfoEndpoint                       string   `json:"userinfo_endpoint"`
	JWKSURI                                string   `json:"jwks_uri"`
	ResponseTypesSupported                 []string `json:"response_types_supported"`
	SubjectTypesSupported                  []string `json:"subject_types_supported"`
	IDTokenSigningAlgValuesSupported       []string `json:"id_token_signing_alg_values_supported"`
	ScopesSupported                        []string `json:"scopes_supported"`
	TokenEndpointAuthMethodsSupported      []string `json:"token_endpoint_auth_methods_supported"`
	GrantTypesSupported                    []string `json:"grant_types_supported"`
	CodeChallengeMethodsSupported          []string `json:"code_challenge_methods_supported"`
	ClaimsSupported                        []string `json:"claims_supported"`
	RevocationEndpoint                     string   `json:"revocation_endpoint,omitempty"`
	RevocationEndpointAuthMethodsSupported []string `json:"revocation_endpoint_auth_methods_supported,omitempty"`
}

type JsonWebKey struct {
	Kty string `json:"kty"`
	Use string `json:"use"`
	Alg string `json:"alg"`
	Kid string `json:"kid"`
	N   string `json:"n"`
	E   string `json:"e"`
}

type JsonWebKeySet struct {
	Keys []JsonWebKey `json:"keys"`
}

type TieringCapability struct {
	Enabled   bool   `json:"enabled"`
	ColdStore string `json:"coldStore"`
}

type BackupsCapability struct {
	Enabled        bool   `json:"enabled"`
	Storage        string `json:"storage"`
	Scheduled      bool   `json:"scheduled"`
	MaxPerDatabase int64  `json:"maxPerDatabase"`
	MaxBytes       int64  `json:"maxBytes"`
}

type RealtimeCapability struct {
	Enabled       bool   `json:"enabled"`
	Transport     string `json:"transport"`
	EventIDFormat string `json:"eventIdFormat"`
	MaxPerProject int64  `json:"maxPerProject"`
	MaxPerCaller  int64  `json:"maxPerCaller"`
}

type WebhooksCapability struct {
	Enabled       bool     `json:"enabled"`
	MaxPerProject int64    `json:"maxPerProject"`
	MaxAttempts   int64    `json:"maxAttempts"`
	Events        []string `json:"events"`
}

type AnalyticsCapability struct {
	Enabled              bool    `json:"enabled"`
	FlushIntervalSeconds float64 `json:"flushIntervalSeconds"`
	MinuteRetentionHours float64 `json:"minuteRetentionHours"`
	HourRetentionDays    float64 `json:"hourRetentionDays"`
}

type BillingCapability struct {
	Enabled   bool     `json:"enabled"`
	Provider  string   `json:"provider"`
	Providers []string `json:"providers,omitempty"`
}

type KeyAccessCapability struct {
	TenantLimits bool `json:"tenantLimits"`
}

type OAuthCapability struct {
	Enabled         bool     `json:"enabled"`
	Issuer          string   `json:"issuer"`
	SocialProviders []string `json:"socialProviders"`
}

type DiscoveryLimits struct {
	MaxObjectBytes         int64 `json:"maxObjectBytes"`
	MaxRequestBodyBytes    int64 `json:"maxRequestBodyBytes"`
	AuthRateLimitPerMinute int64 `json:"authRateLimitPerMinute"`
}

type LiveCapability struct {
	Enabled             bool     `json:"enabled"`
	Protocol            string   `json:"protocol"`
	MaxQueriesPerStream int64    `json:"maxQueriesPerStream"`
	MaxRowsPerQuery     int64    `json:"maxRowsPerQuery"`
	Formats             []string `json:"formats"`
	Consistency         string   `json:"consistency"`
}

type DiscoveryCapabilities struct {
	Tiering   TieringCapability    `json:"tiering"`
	Backups   BackupsCapability    `json:"backups"`
	Realtime  RealtimeCapability   `json:"realtime"`
	Webhooks  WebhooksCapability   `json:"webhooks"`
	Analytics AnalyticsCapability  `json:"analytics"`
	Billing   BillingCapability    `json:"billing"`
	OAuth     OAuthCapability      `json:"oAuth"`
	Limits    DiscoveryLimits      `json:"limits"`
	Live      *LiveCapability      `json:"live,omitempty"`
	Email     *bool                `json:"email,omitempty"`
	Keys      *KeyAccessCapability `json:"keys,omitempty"`
}

type DiscoveryResponse struct {
	Service      string                `json:"service"`
	Region       string                `json:"region"`
	Node         string                `json:"node"`
	PublicURL    string                `json:"publicUrl"`
	Regions      []RegionPeer          `json:"regions"`
	Endpoints    DiscoveryEndpoints    `json:"endpoints"`
	Capabilities DiscoveryCapabilities `json:"capabilities"`
	Warnings     []string              `json:"warnings,omitempty"`
}
