use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::collections::BTreeMap;

use crate::models_analytics::AnalyticsRouteStat;
use crate::redact::{redacted_debug, Redacted};

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct UserInfo {
    pub id: String,
    pub email: String,
    pub name: String,
    pub created_at: String,
    pub email_verified: Option<bool>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct AccountSummary {
    pub user: UserInfo,
    pub mfa_enabled: bool,
    pub linked_providers: Vec<String>,
    pub plan_slug: String,
    pub plan_name: String,
    pub subscription_status: String,
    pub cancel_at_period_end: bool,
    pub current_period_end: Option<String>,
    pub owned_projects: i64,
    pub shared_projects: i64,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SocialIdentity {
    pub provider: String,
    pub email: String,
    pub created_at: String,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SocialIdentityList {
    pub items: Vec<SocialIdentity>,
    pub available_providers: Vec<String>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct SocialIdentityUnlinked {
    pub provider: String,
    pub unlinked: bool,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AccountStepUpRequirements {
    pub password_required: bool,
    pub code_required: bool,
    pub sign_in_required: bool,
    pub recent_sign_in_until: Option<String>,
}

#[derive(Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct AuthResponse {
    pub token: String,
    pub user: UserInfo,
}

#[derive(Clone, PartialEq)]
pub enum LoginResponse {
    Authenticated(AuthResponse),
    MfaRequired { challenge_token: String },
}

impl std::fmt::Debug for LoginResponse {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            Self::Authenticated(auth) => f.debug_tuple("Authenticated").field(auth).finish(),
            Self::MfaRequired { .. } => f.debug_struct("MfaRequired").field("challenge_token", &Redacted).finish(),
        }
    }
}

#[derive(Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub(crate) struct RawLoginResponse {
    pub token: Option<String>,
    pub user: Option<UserInfo>,
    pub mfa_required: Option<bool>,
    pub challenge_token: Option<String>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct LogoutResponse {
    pub signed_out: bool,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct MfaStatus {
    pub enabled: bool,
    pub recovery_codes_remaining: i64,
    pub enabled_at: Option<String>,
}

#[derive(Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct MfaSetup {
    pub secret: String,
    pub otpauth_uri: String,
    pub recovery_codes: Vec<String>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct MfaConfirmation {
    pub enabled: bool,
    pub recovery_codes_remaining: i64,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct MfaDisabled {
    pub enabled: bool,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct SessionInfo {
    pub id: String,
    pub created_at: String,
    pub expires_at: String,
    pub current: bool,
    pub browser: Option<String>,
    pub system: Option<String>,
    pub country: Option<String>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct SessionsRevokedResponse {
    pub revoked: i64,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct AccountDeletedResponse {
    pub id: String,
    pub deleted_projects: i64,
    pub deleted: bool,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct PasswordChangedResponse {
    pub changed: bool,
    pub revoked_sessions: i64,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct EmailVerifiedResponse {
    pub verified: bool,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct ResendVerificationResponse {
    pub sent: bool,
    pub already_verified: bool,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct ForgotPasswordResponse {
    pub accepted: bool,
    pub message: String,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct PasswordResetResponse {
    pub reset: bool,
    pub revoked_sessions: i64,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct ProjectInfo {
    pub id: String,
    pub name: String,
    pub owner_id: String,
    pub created_at: String,
    pub role: Option<String>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct ApiKeyInfo {
    pub id: String,
    pub project_id: String,
    pub name: String,
    pub prefix: String,
    pub created_at: String,
    pub scopes: Option<Vec<String>>,
    pub expires_at: Option<String>,
    pub last_used_at: Option<String>,
    pub tenants: Option<crate::models_keys::ApiKeyTenants>,
    pub project_databases: Option<bool>,
    pub tenant_tokens: bool,
}

#[derive(Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct CreatedApiKeyResponse {
    pub key: ApiKeyInfo,
    pub secret: String,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct ProjectMemberInfo {
    pub user_id: String,
    pub email: String,
    pub name: String,
    pub role: String,
    pub joined_at: String,
    pub invited_by: Option<String>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct ProjectInviteInfo {
    pub id: String,
    pub project_id: String,
    pub email: String,
    pub role: String,
    pub invited_by: String,
    pub expires_at: String,
    pub created_at: String,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct ProjectMembersResponse {
    pub members: Vec<ProjectMemberInfo>,
    pub invites: Vec<ProjectInviteInfo>,
}

#[derive(Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct CreatedProjectInviteResponse {
    pub invite: ProjectInviteInfo,
    pub token: String,
    pub accept_url: String,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct AcceptedProjectInviteResponse {
    pub project_id: String,
    pub role: String,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct ProjectInvitePreview {
    pub project_name: String,
    pub role: String,
    pub expires_at: String,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct ProjectMemberRoleResponse {
    pub project_id: String,
    pub user_id: String,
    pub role: String,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct MemberCreatedCredentials {
    pub api_keys: u32,
    pub webhooks: u32,
    pub oauth_clients: u32,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct MemberRevokedCredentials {
    pub api_keys: u32,
    pub webhooks: u32,
    pub oauth_clients: u32,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct MemberCredentialEntry {
    pub kind: String,
    pub id: String,
    pub name: String,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct RemovedProjectMemberResponse {
    pub removed: bool,
    pub user_id: String,
    pub created_credentials: MemberCreatedCredentials,
    pub revoked_credentials: MemberRevokedCredentials,
    pub revoked: Vec<MemberCredentialEntry>,
    pub kept: Vec<MemberCredentialEntry>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct AuditLogEntry {
    pub id: String,
    pub project_id: String,
    pub actor_type: String,
    pub actor_id: String,
    pub actor_label: String,
    pub action: String,
    pub target_type: String,
    pub target_id: String,
    pub created_at: String,
    pub metadata: Option<BTreeMap<String, String>>,
    pub ip_address: Option<String>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct PlanLimits {
    pub max_projects: i64,
    pub max_databases_per_project: i64,
    pub max_buckets_per_project: i64,
    pub max_storage_bytes: i64,
    pub max_monthly_requests: i64,
    pub max_regions_per_database: Option<i64>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct FreeReadCdnPolicy {
    pub max_age_seconds: i64,
    pub stale_while_revalidate_seconds: i64,
    pub read_token_ttl_seconds: i64,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct BillingPlan {
    pub usage_billing: Option<String>,
    pub per_million_requests_cents: Option<i64>,
    #[serde(rename = "perGiBMonthCents")]
    pub per_gib_month_cents: Option<i64>,
    #[serde(rename = "perExtraGiBMonthCents")]
    pub per_extra_gib_month_cents: Option<i64>,
    pub max_authorized_storage_bytes: Option<i64>,
    pub free_read_cdn: Option<FreeReadCdnPolicy>,
    pub id: String,
    pub slug: String,
    pub name: String,
    pub monthly_price_cents: i64,
    pub currency: String,
    pub stripe_price_id: Option<String>,
    pub limits: PlanLimits,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct BillingSubscription {
    pub id: String,
    pub user_id: String,
    pub plan_slug: String,
    pub plan_name: String,
    pub status: String,
    pub stripe_customer_id: Option<String>,
    pub stripe_subscription_id: Option<String>,
    pub current_period_end: Option<String>,
    pub cancel_at_period_end: bool,
    pub limits: PlanLimits,
    pub checkout_blocked: Option<bool>,
    pub checkout_blocked_reason: Option<String>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct CheckoutSession {
    pub session_id: String,
    pub url: String,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct BillingPortalSession {
    pub url: String,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct ProjectUsage {
    pub project_id: String,
    pub period: String,
    pub plan_slug: String,
    pub databases_count: i64,
    pub buckets_count: i64,
    pub objects_count: i64,
    pub storage_bytes: i64,
    pub api_keys_count: i64,
    pub monthly_requests: i64,
    pub monthly_rows_read: i64,
    pub monthly_rows_written: i64,
    pub monthly_frames: i64,
    pub monthly_bytes_in: i64,
    pub monthly_bytes_out: i64,
    pub limits: PlanLimits,
    pub subscription_status: String,
    pub effective_plan_slug: String,
    pub object_bytes: i64,
    pub function_code_bytes: i64,
    pub database_bytes: i64,
    pub backup_bytes: i64,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct RequestBudget {
    pub rate_cents_per_million: i64,
    pub cap_cents: i64,
    pub request_limit: i64,
    pub extra_requests: i64,
    pub estimated_extra_cents: i64,
    pub stopped: bool,
}

#[derive(Debug, Clone, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct SetRequestBudget {
    pub period: String,
    pub plan_slug: String,
    pub rate_cents_per_million: i64,
    pub cap_cents: i64,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct StorageBudget {
    #[serde(rename = "rateCentsPerGiBMonth")]
    pub rate_cents_per_gib_month: i64,
    #[serde(rename = "extraGiB")]
    pub extra_gib: i64,
    #[serde(rename = "minExtraGiB")]
    pub min_extra_gib: i64,
    #[serde(rename = "maxExtraGiB")]
    pub max_extra_gib: i64,
    pub included_bytes: i64,
    pub storage_limit_bytes: i64,
    pub billable_bytes: i64,
    pub billed_byte_hours: i64,
    pub estimated_extra_cents: i64,
    pub max_monthly_cents: i64,
}

#[derive(Debug, Clone, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct SetStorageBudget {
    pub plan_slug: String,
    #[serde(rename = "rateCentsPerGiBMonth")]
    pub rate_cents_per_gib_month: i64,
    #[serde(rename = "extraGiB")]
    pub extra_gib: i64,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct AccountUsage {
    pub estimated_monthly_cost_cents: Option<i64>,
    pub request_budget: Option<RequestBudget>,
    pub storage_budget: Option<StorageBudget>,
    pub request_alert_percent: Option<i64>,
    pub storage_alert_percent: Option<i64>,
    pub spending_caps_blocked_reason: Option<String>,
    pub user_id: String,
    pub period: String,
    pub plan_slug: String,
    pub effective_plan_slug: String,
    pub subscription_status: String,
    pub projects_count: i64,
    pub databases_count: i64,
    pub buckets_count: i64,
    pub objects_count: i64,
    pub api_keys_count: i64,
    pub object_bytes: i64,
    pub function_code_bytes: i64,
    pub database_bytes: i64,
    pub backup_bytes: i64,
    pub storage_bytes: i64,
    pub monthly_requests: i64,
    pub monthly_rows_read: i64,
    pub monthly_rows_written: i64,
    pub monthly_frames: i64,
    pub monthly_bytes_in: i64,
    pub monthly_bytes_out: i64,
    pub limits: PlanLimits,
    pub items: Vec<ProjectUsage>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct LatencySummary {
    pub p50: f64,
    pub p95: f64,
    pub p99: f64,
    pub avg: f64,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct AnalyticsTotals {
    pub requests: i64,
    pub status2xx: i64,
    pub status4xx: i64,
    pub status5xx: i64,
    pub error_rate: f64,
    pub bytes_in: i64,
    pub bytes_out: i64,
    pub latency_ms: LatencySummary,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct AnalyticsBucket {
    pub bucket_start: String,
    pub requests: i64,
    pub errors: i64,
    pub bytes_in: i64,
    pub bytes_out: i64,
    pub p50_ms: f64,
    pub p95_ms: f64,
    pub p99_ms: f64,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct AnalyticsEndpointStat {
    pub endpoint_group: String,
    pub requests: i64,
    pub errors: i64,
    pub p95_ms: f64,
    pub bytes_out: i64,
    pub avg_ms: Option<f64>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct AnalyticsStorage {
    pub hot_db_bytes: i64,
    pub cold_db_bytes: i64,
    pub blob_bytes: i64,
    pub total_bytes: i64,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct ProjectAnalytics {
    pub project_id: String,
    pub range: String,
    pub database: Option<String>,
    pub totals: AnalyticsTotals,
    pub series: Vec<AnalyticsBucket>,
    pub endpoints: Vec<AnalyticsEndpointStat>,
    pub routes: Vec<AnalyticsRouteStat>,
    pub storage: AnalyticsStorage,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct MetricsSummary {
    pub project_id: String,
    pub range: String,
    pub requests: i64,
    pub errors: i64,
    pub error_rate: f64,
    pub p50_ms: f64,
    pub p95_ms: f64,
    pub p99_ms: f64,
    pub bytes_in: i64,
    pub bytes_out: i64,
    pub hot_db_bytes: i64,
    pub cold_db_bytes: i64,
    pub blob_bytes: i64,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct WebhookInfo {
    pub id: String,
    pub project_id: String,
    pub url: String,
    pub secret_prefix: String,
    pub events: Vec<String>,
    pub enabled: bool,
    pub description: Option<String>,
    pub created_at: String,
    pub updated_at: String,
    pub database: Option<String>,
}

#[derive(Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct CreatedWebhookResponse {
    pub id: String,
    pub project_id: String,
    pub url: String,
    pub secret: String,
    pub secret_prefix: String,
    pub events: Vec<String>,
    pub enabled: bool,
    pub description: Option<String>,
    pub created_at: String,
    pub updated_at: String,
    pub database: Option<String>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct WebhookDeliveryInfo {
    pub id: String,
    pub webhook_id: String,
    pub project_id: String,
    pub event_id: String,
    pub event_type: String,
    pub status: String,
    pub attempt_count: i64,
    pub max_attempts: i64,
    pub last_status_code: Option<i64>,
    pub last_error: Option<String>,
    pub last_duration_ms: Option<i64>,
    pub next_attempt_at: Option<String>,
    pub delivered_at: Option<String>,
    pub created_at: String,
}

#[derive(Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct RotatedWebhookSecretResponse {
    pub id: String,
    pub secret: String,
    pub secret_prefix: String,
    pub previous_secret_expires_at: String,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct OAuthClientInfo {
    pub id: String,
    pub project_id: String,
    pub client_id: String,
    pub name: String,
    pub redirect_uris: Vec<String>,
    pub scopes: String,
    pub is_public: bool,
    pub created_at: String,
}

#[derive(Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct CreatedOAuthClientResponse {
    pub client: OAuthClientInfo,
    pub client_secret: Option<String>,
}

#[derive(Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(default)]
pub struct OAuthTokenResponse {
    pub access_token: String,
    pub token_type: String,
    pub expires_in: i64,
    pub refresh_token: Option<String>,
    pub id_token: Option<String>,
    pub scope: String,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(default)]
pub struct OidcUserInfo {
    pub sub: String,
    pub email: Option<String>,
    pub email_verified: Option<bool>,
    pub name: Option<String>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(default)]
pub struct OAuthRevokeResponse {
    pub revoked: bool,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct HealthResponse {
    pub status: String,
    pub region: String,
    pub node: String,
}

#[non_exhaustive]
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct RegionPeer {
    pub region: String,
    pub name: String,
    pub url: String,
    pub status: String,
}

#[non_exhaustive]
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct DiscoveryResponse {
    pub service: String,
    pub region: String,
    pub node: String,
    pub public_url: String,
    pub regions: Vec<RegionPeer>,
    pub endpoints: BTreeMap<String, String>,
    pub capabilities: Value,
    pub warnings: Option<Vec<String>>,
}

#[non_exhaustive]
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct LiveCapability {
    pub enabled: bool,
    pub protocol: String,
    pub max_queries_per_stream: u32,
    pub max_rows_per_query: u32,
    pub formats: Vec<String>,
    pub consistency: String,
}

impl DiscoveryResponse {
    pub fn live(&self) -> Option<LiveCapability> {
        let live = self.capabilities.get("live").filter(|value| value.is_object())?;
        LiveCapability::deserialize(live).ok()
    }
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(default)]
pub struct JsonWebKey {
    pub kty: String,
    #[serde(rename = "use")]
    pub key_use: String,
    pub alg: String,
    pub kid: String,
    pub n: String,
    pub e: String,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(default)]
pub struct JsonWebKeySet {
    pub keys: Vec<JsonWebKey>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(default)]
pub struct OpenIdConfiguration {
    pub issuer: String,
    pub authorization_endpoint: String,
    pub token_endpoint: String,
    pub userinfo_endpoint: String,
    pub jwks_uri: String,
    pub response_types_supported: Vec<String>,
    pub subject_types_supported: Vec<String>,
    pub id_token_signing_alg_values_supported: Vec<String>,
    pub scopes_supported: Vec<String>,
    pub token_endpoint_auth_methods_supported: Vec<String>,
    pub grant_types_supported: Vec<String>,
    pub code_challenge_methods_supported: Vec<String>,
    pub claims_supported: Vec<String>,
    pub revocation_endpoint: Option<String>,
    pub revocation_endpoint_auth_methods_supported: Vec<String>,
}

redacted_debug!(AuthResponse { user } secret { token });
redacted_debug!(RawLoginResponse { user, mfa_required } secret { token, challenge_token });
redacted_debug!(MfaSetup {  } secret { secret, otpauth_uri, recovery_codes });
redacted_debug!(CreatedApiKeyResponse { key } secret { secret });
redacted_debug!(CreatedProjectInviteResponse { invite } secret { token, accept_url });
redacted_debug!(CreatedWebhookResponse { id, project_id, url, secret_prefix, events, enabled, description, created_at, updated_at, database } secret { secret });
redacted_debug!(RotatedWebhookSecretResponse { id, secret_prefix, previous_secret_expires_at } secret { secret });
redacted_debug!(CreatedOAuthClientResponse { client } secret { client_secret });
redacted_debug!(OAuthTokenResponse { token_type, expires_in, scope } secret { access_token, refresh_token, id_token });
