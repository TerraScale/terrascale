use std::fmt;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum ErrorKind {
    Http,
    Network,
    Timeout,
    Aborted,
    Parse,
    Invalid,
}

impl ErrorKind {
    pub const fn as_str(self) -> &'static str {
        match self {
            Self::Http => "http",
            Self::Network => "network",
            Self::Timeout => "timeout",
            Self::Aborted => "aborted",
            Self::Parse => "parse",
            Self::Invalid => "invalid",
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum ErrorCategory {
    Validation,
    Unauthorized,
    PlanLimitExceeded,
    Forbidden,
    NotFound,
    Conflict,
    PayloadTooLarge,
    RateLimited,
    ServiceUnavailable,
    Server,
    Unexpected,
    Network,
    Timeout,
    Aborted,
    Parse,
    Invalid,
}

impl ErrorCategory {
    pub const fn as_str(self) -> &'static str {
        match self {
            Self::Validation => "validation",
            Self::Unauthorized => "unauthorized",
            Self::PlanLimitExceeded => "plan_limit_exceeded",
            Self::Forbidden => "forbidden",
            Self::NotFound => "not_found",
            Self::Conflict => "conflict",
            Self::PayloadTooLarge => "payload_too_large",
            Self::RateLimited => "rate_limited",
            Self::ServiceUnavailable => "service_unavailable",
            Self::Server => "server",
            Self::Unexpected => "unexpected",
            Self::Network => "network",
            Self::Timeout => "timeout",
            Self::Aborted => "aborted",
            Self::Parse => "parse",
            Self::Invalid => "invalid",
        }
    }
}

pub const fn categorize_status(status: u16) -> ErrorCategory {
    match status {
        400 | 416 | 422 => ErrorCategory::Validation,
        401 => ErrorCategory::Unauthorized,
        402 => ErrorCategory::PlanLimitExceeded,
        403 => ErrorCategory::Forbidden,
        404 => ErrorCategory::NotFound,
        409 | 412 => ErrorCategory::Conflict,
        413 => ErrorCategory::PayloadTooLarge,
        429 => ErrorCategory::RateLimited,
        503 => ErrorCategory::ServiceUnavailable,
        s if s >= 500 => ErrorCategory::Server,
        _ => ErrorCategory::Unexpected,
    }
}

pub const fn categorize(kind: ErrorKind, status: Option<u16>) -> ErrorCategory {
    match kind {
        ErrorKind::Network => ErrorCategory::Network,
        ErrorKind::Timeout => ErrorCategory::Timeout,
        ErrorKind::Aborted => ErrorCategory::Aborted,
        ErrorKind::Parse => ErrorCategory::Parse,
        ErrorKind::Invalid => ErrorCategory::Invalid,
        ErrorKind::Http => match status {
            Some(s) => categorize_status(s),
            None => categorize_status(0),
        },
    }
}

pub const REDIRECTED: &str = "redirected";
pub const CONNECTION_FAILED: &str = "connection_failed";
pub const EVENT_TOO_LARGE: &str = "event_too_large";
pub const INVALID_CURSOR: &str = "invalid_cursor";
pub const TOKEN_UNAVAILABLE: &str = "token_unavailable";
pub const UNKNOWN_REGION: &str = "unknown_region";
pub const REGION_UNAVAILABLE: &str = "region_unavailable";
pub const UPSTREAM_UNAVAILABLE: &str = "upstream_unavailable";
pub const UPSTREAM_TIMEOUT: &str = "upstream_timeout";
pub const VALIDATION_ERROR: &str = "validation_error";
pub const UNAUTHORIZED: &str = "unauthorized";
pub const FORBIDDEN: &str = "forbidden";
pub const CONFLICT: &str = "conflict";
pub const NOT_FOUND: &str = "not_found";
pub const PROJECT_NOT_FOUND: &str = "project_not_found";
pub const DATABASE_NOT_FOUND: &str = "database_not_found";
pub const COLLECTION_NOT_FOUND: &str = "collection_not_found";
pub const COLLECTION_EXISTS: &str = "collection_exists";
pub const DOCUMENT_NOT_FOUND: &str = "document_not_found";
pub const BUCKET_NOT_FOUND: &str = "bucket_not_found";
pub const OBJECT_NOT_FOUND: &str = "object_not_found";
pub const BACKUP_NOT_FOUND: &str = "backup_not_found";
pub const BACKUP_CORRUPT: &str = "backup_corrupt";
pub const PRECONDITION_FAILED: &str = "precondition_failed";
pub const PERSONAL_DATABASES_DISABLED: &str = "personal_databases_disabled";
pub const PERSONAL_DATABASE_BLOCKED: &str = "personal_database_blocked";
pub const PERSONAL_DATABASE_PENDING: &str = "personal_database_pending";
pub const UNIQUE_VIOLATION: &str = "unique_violation";
pub const FOREIGN_KEY_VIOLATION: &str = "foreign_key_violation";
pub const PLAN_LIMIT_EXCEEDED: &str = "plan_limit_exceeded";
pub const RATE_LIMITED: &str = "rate_limited";
pub const EVICTION_CONFLICT: &str = "eviction_conflict";
pub const INVALID_BOOKMARK: &str = "invalid_bookmark";
pub const PROJECT_MISMATCH: &str = "project_mismatch";
pub const EMAIL_UNVERIFIED: &str = "email_unverified";
pub const SUBSCRIPTION_EXISTS: &str = "subscription_exists";
pub const SUBSCRIPTION_ACTIVE: &str = "subscription_active";
pub const BILLING_CUSTOMER_SHARED: &str = "billing_customer_shared";
pub const BILLING_NOT_CONFIGURED: &str = "billing_not_configured";
pub const BILLING_PROVIDER_ERROR: &str = "billing_provider_error";
pub const NO_BILLING_CUSTOMER: &str = "no_billing_customer";
pub const PLAN_NOT_FOUND: &str = "plan_not_found";
pub const PLAN_NOT_PURCHASABLE: &str = "plan_not_purchasable";
pub const STRIPE_ERROR: &str = "stripe_error";
pub const QUOTA_UNAVAILABLE: &str = "quota_unavailable";
pub const FEATURE_DISABLED: &str = "feature_disabled";
pub const FEATURE_UNAVAILABLE: &str = "feature_unavailable";
pub const API_KEY_REQUIRED: &str = "api_key_required";
pub const STORAGE_ERROR: &str = "storage_error";
pub const USER_NOT_FOUND: &str = "user_not_found";
pub const PASSWORD_REQUIRED: &str = "password_required";
pub const INVALID_PASSWORD: &str = "invalid_password";
pub const MFA_CODE_REQUIRED: &str = "mfa_code_required";
pub const REAUTHENTICATION_REQUIRED: &str = "reauthentication_required";
pub const INVALID_MFA_CODE: &str = "invalid_mfa_code";
pub const INVALID_MFA_CHALLENGE: &str = "invalid_mfa_challenge";
pub const LAST_AUTH_METHOD: &str = "last_auth_method";
pub const MFA_NOT_PENDING: &str = "mfa_not_pending";
pub const SOCIAL_IDENTITY_NOT_FOUND: &str = "social_identity_not_found";
pub const QUERY_TIMEOUT: &str = "query_timeout";
pub const TRANSACTION_TIMEOUT: &str = "transaction_timeout";
pub const STRONG_OWNER_UNAVAILABLE: &str = "strong_owner_unavailable";
pub const QUEUE_MOVING: &str = "queue_moving";
pub const STRONG_OUTCOME_UNKNOWN: &str = "strong_outcome_unknown";
pub const STRONG_CONSISTENCY_UNAVAILABLE: &str = "strong_consistency_unavailable";
pub const DIGEST_MISMATCH: &str = "digest_mismatch";
pub const SETTLE_TIMEOUT: &str = "settle_timeout";

const NON_RETRYABLE_CODES: [&str; 6] = [
    "feature_unavailable",
    "billing_not_configured",
    "provider_not_configured",
    "tiering_disabled",
    "query_timeout",
    "transaction_timeout",
];

#[non_exhaustive]
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SdkError {
    pub kind: ErrorKind,
    pub category: ErrorCategory,
    pub status: Option<u16>,
    pub code: String,
    pub message: String,
    pub request_id: Option<String>,
    pub retry_after_seconds: Option<u64>,
    pub outcome_unknown: bool,
    edge: Option<Box<EdgeRoute>>,
    retryable: bool,
}

#[derive(Debug, Clone, PartialEq, Eq)]
struct EdgeRoute {
    region: Option<String>,
    failover: Option<Vec<String>>,
    operation: Option<ErrorOperation>,
}

#[derive(Debug, Clone, Default, PartialEq, Eq)]
#[non_exhaustive]
pub struct ErrorOperation {
    pub index: u64,
    pub collection: Option<String>,
    pub id: Option<String>,
}

pub type SdkResult<T> = Result<T, SdkError>;

impl SdkError {
    pub fn new(kind: ErrorKind, code: impl Into<String>, message: impl Into<String>, status: Option<u16>) -> Self {
        Self {
            kind,
            category: categorize(kind, status),
            status,
            code: code.into(),
            message: message.into(),
            request_id: None,
            retry_after_seconds: None,
            outcome_unknown: false,
            edge: None,
            retryable: false,
        }
        .classify(false)
    }

    pub fn with_request_id(mut self, request_id: Option<String>) -> Self {
        self.request_id = request_id;
        self
    }

    pub fn with_retry_after(mut self, seconds: Option<u64>) -> Self {
        self.retry_after_seconds = seconds;
        self
    }

    pub fn with_edge(mut self, region: Option<String>, failover: Option<Vec<String>>) -> Self {
        let operation = self.edge.take().and_then(|edge| edge.operation);
        self.edge = (region.is_some() || failover.is_some() || operation.is_some())
            .then(|| Box::new(EdgeRoute { region, failover, operation }));
        self
    }

    pub(crate) fn with_operation(mut self, operation: Option<ErrorOperation>) -> Self {
        if let Some(operation) = operation {
            let edge = self.edge.get_or_insert_with(|| Box::new(EdgeRoute { region: None, failover: None, operation: None }));
            edge.operation = Some(operation);
        }
        self
    }

    pub fn operation(&self) -> Option<&ErrorOperation> {
        self.edge.as_ref().and_then(|edge| edge.operation.as_ref())
    }

    pub fn region(&self) -> Option<&str> {
        self.edge.as_ref().and_then(|edge| edge.region.as_deref())
    }

    pub fn failover(&self) -> Option<&[String]> {
        self.edge.as_ref().and_then(|edge| edge.failover.as_deref())
    }

    pub fn is_retryable(&self) -> bool {
        self.retryable
    }

    pub fn is_outcome_unknown(&self) -> bool {
        self.outcome_unknown
    }

    pub(crate) fn never_retryable(&self) -> bool {
        NON_RETRYABLE_CODES.contains(&self.code.as_str())
    }

    pub(crate) fn classify(mut self, idempotent: bool) -> Self {
        let blocked = self.never_retryable();
        let never_sent = self.kind == ErrorKind::Network && matches!(self.code.as_str(), CONNECTION_FAILED | TOKEN_UNAVAILABLE)
            || self.code == STRONG_OWNER_UNAVAILABLE
            || self.code == QUEUE_MOVING;
        let rate_limited = self.status == Some(429);
        let maybe_applied = !never_sent
            && (matches!(self.kind, ErrorKind::Timeout | ErrorKind::Network) || matches!(self.status, Some(502..=504)));
        self.retryable = !blocked && (never_sent || rate_limited || (idempotent && maybe_applied));
        let followed = self.code == REDIRECTED && self.outcome_unknown;
        self.outcome_unknown = followed || (!idempotent && !blocked && maybe_applied);
        self
    }

    pub(crate) fn with_outcome_unknown(mut self, outcome_unknown: bool) -> Self {
        self.outcome_unknown = outcome_unknown;
        self
    }

    pub(crate) fn with_retryable(mut self, retryable: bool) -> Self {
        self.retryable = retryable;
        self
    }

    pub fn validation_error(message: impl Into<String>) -> Self {
        Self::new(ErrorKind::Invalid, "validation_error", message, None)
    }

    pub fn invalid_document(message: impl Into<String>) -> Self {
        Self::new(ErrorKind::Invalid, "invalid_document", message, None)
    }

    pub fn invalid_request(message: impl Into<String>) -> Self {
        Self::new(ErrorKind::Invalid, "invalid_request", message, None)
    }

    pub fn empty_response(status: Option<u16>) -> Self {
        Self::new(
            ErrorKind::Parse,
            "empty_response",
            "Expected a JSON response body but the body was empty.",
            status,
        )
    }

    pub fn invalid_json(detail: impl fmt::Display, status: Option<u16>) -> Self {
        Self::new(
            ErrorKind::Parse,
            "invalid_json",
            format!("Failed to parse JSON response: {detail}"),
            status,
        )
    }

    pub fn parse_error(message: impl Into<String>) -> Self {
        Self::new(ErrorKind::Parse, "parse_error", message, None)
    }

    pub fn precondition_failed(message: impl Into<String>) -> Self {
        Self::new(ErrorKind::Http, "precondition_failed", message, Some(412))
    }

    pub fn timeout(timeout_ms: u64) -> Self {
        Self::new(
            ErrorKind::Timeout,
            "timeout",
            format!("Request timed out after {timeout_ms}ms."),
            None,
        )
    }

    pub fn idle_timeout(idle_ms: u64, what: &str) -> Self {
        Self::new(
            ErrorKind::Timeout,
            "idle_timeout",
            format!("No data or heartbeat received on the {what} for {idle_ms}ms."),
            None,
        )
    }

    pub fn aborted(message: impl Into<String>) -> Self {
        Self::new(ErrorKind::Aborted, "aborted", message, None)
    }

    pub fn network(detail: impl fmt::Display) -> Self {
        Self::new(
            ErrorKind::Network,
            "network_error",
            format!("Network request failed: {detail}"),
            None,
        )
    }

    pub fn connection_failed(detail: impl fmt::Display) -> Self {
        Self::new(
            ErrorKind::Network,
            CONNECTION_FAILED,
            format!("Could not connect to the server: {detail}"),
            None,
        )
    }

    pub fn token_unavailable(cause: &SdkError) -> Self {
        Self::new(ErrorKind::Network, TOKEN_UNAVAILABLE, format!("The token provider failed: {cause}"), None)
    }

    pub(crate) fn callback_panicked(what: &str) -> Self {
        Self::new(ErrorKind::Network, "callback_panicked", format!("The {what} panicked."), None)
    }

    pub fn event_too_large(limit_bytes: usize) -> Self {
        Self::new(
            ErrorKind::Parse,
            EVENT_TOO_LARGE,
            format!("A server-sent event exceeded the {limit_bytes}-byte limit; the stream reconnects with backoff. Raise the max_event_bytes option to accept larger events."),
            None,
        )
    }

    pub fn invalid_cursor(cursor: &str) -> Self {
        Self::new(
            ErrorKind::Parse,
            INVALID_CURSOR,
            format!("The server returned cursor {cursor:?} a second time; the page stream stopped instead of looping."),
            None,
        )
    }

    pub fn stream_ended(what: &str) -> Self {
        Self::new(ErrorKind::Network, "stream_ended", format!("The {what} ended."), None)
    }

    pub fn invalid_event_stream(message: impl Into<String>, status: Option<u16>) -> Self {
        Self::new(ErrorKind::Parse, "invalid_event_stream", message, status)
    }

    pub fn from_reqwest(error: &reqwest::Error) -> Self {
        if error.is_connect() {
            return Self::connection_failed(error);
        }
        if error.is_timeout() {
            return Self::new(ErrorKind::Timeout, "timeout", format!("Request timed out: {error}"), None);
        }
        if error.is_builder() || error.is_request() && error.url().is_none() {
            return Self::invalid_request(format!("Failed to prepare request: {error}"));
        }
        Self::network(error)
    }
}

impl fmt::Display for SdkError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self.status {
            Some(status) => write!(f, "{} ({} {}): {}", self.code, self.kind.as_str(), status, self.message),
            None => write!(f, "{} ({}): {}", self.code, self.kind.as_str(), self.message),
        }
    }
}

impl std::error::Error for SdkError {}

pub(crate) fn fallback_code(status: u16) -> &'static str {
    match status {
        400 => "bad_request",
        401 => "unauthorized",
        402 => "plan_limit_exceeded",
        403 => "forbidden",
        404 => "not_found",
        409 => "conflict",
        412 => "precondition_failed",
        413 => "payload_too_large",
        416 => "invalid_range",
        429 => "rate_limited",
        503 => "service_unavailable",
        s if s >= 500 => "server_error",
        _ => "http_error",
    }
}
