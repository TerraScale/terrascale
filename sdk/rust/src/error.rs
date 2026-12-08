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

pub const CONNECTION_FAILED: &str = "connection_failed";
pub const EVENT_TOO_LARGE: &str = "event_too_large";
pub const INVALID_CURSOR: &str = "invalid_cursor";
pub const TOKEN_UNAVAILABLE: &str = "token_unavailable";
pub const UNKNOWN_REGION: &str = "unknown_region";
pub const REGION_UNAVAILABLE: &str = "region_unavailable";
pub const UPSTREAM_UNAVAILABLE: &str = "upstream_unavailable";
pub const UPSTREAM_TIMEOUT: &str = "upstream_timeout";

const NON_RETRYABLE_CODES: [&str; 5] = [
    "feature_unavailable",
    "billing_not_configured",
    "provider_not_configured",
    "tiering_disabled",
    "query_timeout",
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
        self.edge = (region.is_some() || failover.is_some()).then(|| Box::new(EdgeRoute { region, failover }));
        self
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

    pub(crate) fn classify(mut self, idempotent: bool) -> Self {
        let blocked = NON_RETRYABLE_CODES.contains(&self.code.as_str());
        let never_sent = self.code == CONNECTION_FAILED || self.code == TOKEN_UNAVAILABLE;
        let rate_limited = self.status == Some(429);
        let maybe_applied = !never_sent
            && (matches!(self.kind, ErrorKind::Timeout | ErrorKind::Network) || matches!(self.status, Some(502..=504)));
        self.retryable = !blocked && (never_sent || rate_limited || (idempotent && maybe_applied));
        self.outcome_unknown = !idempotent && !blocked && maybe_applied;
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
