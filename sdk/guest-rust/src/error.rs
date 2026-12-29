use std::fmt;

use serde::{Deserialize, Serialize};

pub type Result<T> = std::result::Result<T, Error>;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum ErrorCode {
    InvalidRequest,
    NotFound,
    Conflict,
    PreconditionFailed,
    Forbidden,
    LimitExceeded,
    QuotaExceeded,
    Unavailable,
    WrongRegion,
    Timeout,
    BlockedAddress,
    UpstreamFailed,
    Internal,
}

impl ErrorCode {
    pub const fn as_str(self) -> &'static str {
        match self {
            Self::InvalidRequest => "invalid_request",
            Self::NotFound => "not_found",
            Self::Conflict => "conflict",
            Self::PreconditionFailed => "precondition_failed",
            Self::Forbidden => "forbidden",
            Self::LimitExceeded => "limit_exceeded",
            Self::QuotaExceeded => "quota_exceeded",
            Self::Unavailable => "unavailable",
            Self::WrongRegion => "wrong_region",
            Self::Timeout => "timeout",
            Self::BlockedAddress => "blocked_address",
            Self::UpstreamFailed => "upstream_failed",
            Self::Internal => "internal",
        }
    }

    pub fn parse(raw: &str) -> Option<Self> {
        match raw {
            "invalid_request" => Some(Self::InvalidRequest),
            "not_found" => Some(Self::NotFound),
            "conflict" => Some(Self::Conflict),
            "precondition_failed" => Some(Self::PreconditionFailed),
            "forbidden" => Some(Self::Forbidden),
            "limit_exceeded" => Some(Self::LimitExceeded),
            "quota_exceeded" => Some(Self::QuotaExceeded),
            "unavailable" => Some(Self::Unavailable),
            "wrong_region" => Some(Self::WrongRegion),
            "timeout" => Some(Self::Timeout),
            "blocked_address" => Some(Self::BlockedAddress),
            "upstream_failed" => Some(Self::UpstreamFailed),
            "internal" => Some(Self::Internal),
            _ => None,
        }
    }

    pub const fn http_status(self) -> u16 {
        match self {
            Self::InvalidRequest => 400,
            Self::NotFound => 404,
            Self::Conflict => 409,
            Self::PreconditionFailed => 412,
            Self::Forbidden => 403,
            Self::LimitExceeded => 429,
            Self::QuotaExceeded => 402,
            Self::Unavailable => 503,
            Self::WrongRegion => 409,
            Self::Timeout => 504,
            Self::BlockedAddress => 403,
            Self::UpstreamFailed => 502,
            Self::Internal => 500,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Error {
    InvalidRequest(String),
    NotFound(String),
    Conflict {
        message: String,
        retryable: bool,
    },
    PreconditionFailed(String),
    Forbidden(String),
    LimitExceeded(String),
    QuotaExceeded(String),
    Unavailable {
        message: String,
        retryable: bool,
    },
    WrongRegion(String),
    Timeout(String),
    BlockedAddress(String),
    UpstreamFailed {
        message: String,
        retryable: bool,
    },
    Internal {
        message: String,
        retryable: bool,
    },
    Unknown {
        code: String,
        message: String,
        retryable: bool,
    },
    Frame(String),
    Codec(String),
    Panic(String),
    Http {
        status: u16,
        message: String,
    },
}

impl Error {
    pub fn from_host(code: impl Into<String>, message: impl Into<String>, retryable: bool) -> Self {
        let code = code.into();
        let message = message.into();
        match ErrorCode::parse(&code) {
            Some(ErrorCode::InvalidRequest) => Self::InvalidRequest(message),
            Some(ErrorCode::NotFound) => Self::NotFound(message),
            Some(ErrorCode::Conflict) => Self::Conflict { message, retryable },
            Some(ErrorCode::PreconditionFailed) => Self::PreconditionFailed(message),
            Some(ErrorCode::Forbidden) => Self::Forbidden(message),
            Some(ErrorCode::LimitExceeded) => Self::LimitExceeded(message),
            Some(ErrorCode::QuotaExceeded) => Self::QuotaExceeded(message),
            Some(ErrorCode::Unavailable) => Self::Unavailable { message, retryable },
            Some(ErrorCode::WrongRegion) => Self::WrongRegion(message),
            Some(ErrorCode::Timeout) => Self::Timeout(message),
            Some(ErrorCode::BlockedAddress) => Self::BlockedAddress(message),
            Some(ErrorCode::UpstreamFailed) => Self::UpstreamFailed { message, retryable },
            Some(ErrorCode::Internal) => Self::Internal { message, retryable },
            None => Self::Unknown {
                code,
                message,
                retryable,
            },
        }
    }

    pub fn invalid_request(message: impl Into<String>) -> Self {
        Self::InvalidRequest(message.into())
    }

    pub fn not_found(message: impl Into<String>) -> Self {
        Self::NotFound(message.into())
    }

    pub fn forbidden(message: impl Into<String>) -> Self {
        Self::Forbidden(message.into())
    }

    pub fn internal(message: impl Into<String>) -> Self {
        Self::Internal {
            message: message.into(),
            retryable: false,
        }
    }

    pub fn http(status: u16, message: impl Into<String>) -> Self {
        Self::Http {
            status,
            message: message.into(),
        }
    }

    pub fn code(&self) -> &str {
        match self {
            Self::InvalidRequest(_) => ErrorCode::InvalidRequest.as_str(),
            Self::NotFound(_) => ErrorCode::NotFound.as_str(),
            Self::Conflict { .. } => ErrorCode::Conflict.as_str(),
            Self::PreconditionFailed(_) => ErrorCode::PreconditionFailed.as_str(),
            Self::Forbidden(_) => ErrorCode::Forbidden.as_str(),
            Self::LimitExceeded(_) => ErrorCode::LimitExceeded.as_str(),
            Self::QuotaExceeded(_) => ErrorCode::QuotaExceeded.as_str(),
            Self::Unavailable { .. } => ErrorCode::Unavailable.as_str(),
            Self::WrongRegion(_) => ErrorCode::WrongRegion.as_str(),
            Self::Timeout(_) => ErrorCode::Timeout.as_str(),
            Self::BlockedAddress(_) => ErrorCode::BlockedAddress.as_str(),
            Self::UpstreamFailed { .. } => ErrorCode::UpstreamFailed.as_str(),
            Self::Internal { .. } => ErrorCode::Internal.as_str(),
            Self::Unknown { code, .. } => code.as_str(),
            Self::Frame(_) => ErrorCode::InvalidRequest.as_str(),
            Self::Codec(_) => ErrorCode::InvalidRequest.as_str(),
            Self::Panic(_) => ErrorCode::Internal.as_str(),
            Self::Http { .. } => ErrorCode::Internal.as_str(),
        }
    }

    pub fn error_code(&self) -> Option<ErrorCode> {
        match self {
            Self::InvalidRequest(_) | Self::Frame(_) | Self::Codec(_) => {
                Some(ErrorCode::InvalidRequest)
            }
            Self::NotFound(_) => Some(ErrorCode::NotFound),
            Self::Conflict { .. } => Some(ErrorCode::Conflict),
            Self::PreconditionFailed(_) => Some(ErrorCode::PreconditionFailed),
            Self::Forbidden(_) => Some(ErrorCode::Forbidden),
            Self::LimitExceeded(_) => Some(ErrorCode::LimitExceeded),
            Self::QuotaExceeded(_) => Some(ErrorCode::QuotaExceeded),
            Self::Unavailable { .. } => Some(ErrorCode::Unavailable),
            Self::WrongRegion(_) => Some(ErrorCode::WrongRegion),
            Self::Timeout(_) => Some(ErrorCode::Timeout),
            Self::BlockedAddress(_) => Some(ErrorCode::BlockedAddress),
            Self::UpstreamFailed { .. } => Some(ErrorCode::UpstreamFailed),
            Self::Internal { .. } | Self::Panic(_) => Some(ErrorCode::Internal),
            Self::Unknown { .. } | Self::Http { .. } => None,
        }
    }

    pub fn message(&self) -> &str {
        match self {
            Self::InvalidRequest(m)
            | Self::NotFound(m)
            | Self::PreconditionFailed(m)
            | Self::Forbidden(m)
            | Self::LimitExceeded(m)
            | Self::QuotaExceeded(m)
            | Self::WrongRegion(m)
            | Self::Timeout(m)
            | Self::BlockedAddress(m)
            | Self::Frame(m)
            | Self::Codec(m)
            | Self::Panic(m) => m.as_str(),
            Self::Conflict { message, .. }
            | Self::Unavailable { message, .. }
            | Self::UpstreamFailed { message, .. }
            | Self::Internal { message, .. }
            | Self::Unknown { message, .. }
            | Self::Http { message, .. } => message.as_str(),
        }
    }

    pub fn retryable(&self) -> bool {
        match self {
            Self::Conflict { retryable, .. }
            | Self::Unavailable { retryable, .. }
            | Self::UpstreamFailed { retryable, .. }
            | Self::Internal { retryable, .. }
            | Self::Unknown { retryable, .. } => *retryable,
            _ => false,
        }
    }

    pub fn http_status(&self) -> u16 {
        match self {
            Self::Http { status, .. } => *status,
            Self::Unknown { .. } => 500,
            _ => self
                .error_code()
                .map_or(500, ErrorCode::http_status),
        }
    }
}

impl fmt::Display for Error {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "{}: {}", self.code(), self.message())
    }
}

impl std::error::Error for Error {}

impl From<serde_json::Error> for Error {
    fn from(value: serde_json::Error) -> Self {
        Self::Codec(value.to_string())
    }
}

impl From<rmp_serde::encode::Error> for Error {
    fn from(value: rmp_serde::encode::Error) -> Self {
        Self::Codec(value.to_string())
    }
}

impl From<rmp_serde::decode::Error> for Error {
    fn from(value: rmp_serde::decode::Error) -> Self {
        Self::Codec(value.to_string())
    }
}

impl From<base64::DecodeError> for Error {
    fn from(value: base64::DecodeError) -> Self {
        Self::Codec(value.to_string())
    }
}

impl From<std::string::FromUtf8Error> for Error {
    fn from(value: std::string::FromUtf8Error) -> Self {
        Self::Codec(value.to_string())
    }
}

impl From<std::str::Utf8Error> for Error {
    fn from(value: std::str::Utf8Error) -> Self {
        Self::Codec(value.to_string())
    }
}

impl From<std::io::Error> for Error {
    fn from(value: std::io::Error) -> Self {
        Self::Internal {
            message: value.to_string(),
            retryable: false,
        }
    }
}

impl From<String> for Error {
    fn from(value: String) -> Self {
        Self::Internal {
            message: value,
            retryable: false,
        }
    }
}

impl From<&'static str> for Error {
    fn from(value: &'static str) -> Self {
        Self::Internal {
            message: value.to_owned(),
            retryable: false,
        }
    }
}
