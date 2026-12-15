pub mod auth;
pub mod auth_features;
pub mod bookmark;
pub mod channel_socket;
pub mod channels;
mod canonical_query;
pub mod client;
pub mod collection;
pub mod database;
pub mod enums;
pub mod error;
pub mod export;
pub mod files;
pub mod filter;
pub mod handler;
mod http_error;
pub mod live;
pub mod models;
pub mod models_account;
pub mod models_tenancy;
pub mod models_tenancy_jobs;
pub mod pagination;
mod path;
pub mod platform;
mod progress;
pub mod projects;
pub mod query;
pub mod queue;
pub mod queue_consume;
mod read_token;
pub mod realtime;
mod redact;
mod region_hint;
pub mod schema;
pub mod tenancy;
mod sse;
mod text;
mod token;
pub mod transaction;
mod transport;
mod transport_call;
mod ulid;
mod websocket;
pub mod unset;
pub mod vector_search;
pub mod webhook_sig;
pub mod webhooks;

#[cfg(test)]
mod tests;

pub use auth::Auth;
pub use auth_features::{FeatureEvaluation, FeatureGate, FeatureOverride, FeatureGates, FeatureSource};
pub use bookmark::{
    BookmarkRef, BookmarkTracker, CausalBookmark, AFFINITY_HEADER, BOOKMARK_HEADER, FAILOVER_HEADER, LIVE_STREAM_HEADER, REGION_HEADER,
};
pub use channel_socket::{Channel, ChannelSocket, ChannelSocketOptions, ChannelSocketStatus, DEFAULT_CHANNEL_BUFFER, DEFAULT_CHANNEL_PING_INTERVAL};
pub use channels::{ChannelEvent, ChannelEventOp, ChannelStats, PresenceMember};
pub use websocket::MAX_CHANNEL_FRAME_BYTES;
pub use client::{ClientOptions, TerraScaleClient};
pub use collection::{Collection, GetOptions, ListOptions, SearchOptions, UpdateOptions, WriteOptions, MAX_BULK_INSERT_DOCUMENTS};
pub use database::{Database, DownloadedBackup};
pub use enums::*;
pub use error::{
    ErrorCategory, ErrorKind, SdkError, SdkResult, BACKUP_CORRUPT, BACKUP_NOT_FOUND, BUCKET_NOT_FOUND, COLLECTION_EXISTS, COLLECTION_NOT_FOUND,
    CONFLICT, CONNECTION_FAILED, DATABASE_NOT_FOUND, DIGEST_MISMATCH, DOCUMENT_NOT_FOUND, EMAIL_UNVERIFIED, EVENT_TOO_LARGE, EVICTION_CONFLICT,
    FORBIDDEN, FOREIGN_KEY_VIOLATION, INVALID_BOOKMARK, INVALID_CURSOR, INVALID_MFA_CHALLENGE, INVALID_MFA_CODE, INVALID_PASSWORD,
    LAST_AUTH_METHOD, MFA_CODE_REQUIRED, MFA_NOT_PENDING,
    NOT_FOUND, OBJECT_NOT_FOUND, PASSWORD_REQUIRED, PERSONAL_DATABASES_DISABLED, PERSONAL_DATABASE_BLOCKED, PERSONAL_DATABASE_PENDING,
    PLAN_LIMIT_EXCEEDED, PRECONDITION_FAILED, PROJECT_MISMATCH, PROJECT_NOT_FOUND, QUERY_TIMEOUT, RATE_LIMITED,
    REAUTHENTICATION_REQUIRED, REGION_UNAVAILABLE, SETTLE_TIMEOUT, SOCIAL_IDENTITY_NOT_FOUND, SUBSCRIPTION_EXISTS, TOKEN_UNAVAILABLE, UNAUTHORIZED, UNIQUE_VIOLATION,
    UNKNOWN_REGION, UPSTREAM_TIMEOUT, UPSTREAM_UNAVAILABLE, VALIDATION_ERROR,
};
pub use export::{CollectionExportFormat, CollectionExportOptions, DownloadedExport, COLLECTION_EXPORT_MAX_LIMIT, NDJSON_MEDIA_TYPE};
pub use files::{ByteRange, Disposition, DownloadedObject, Files, GetObjectOptions, ListObjectsOptions, ObjectMetadata, PutObjectOptions};
pub use filter::{FieldName, Filter, FilterNode};
pub use handler::{HandlerFuture, HttpHandler, HttpRequest, HttpResponse, ResponseBody};
pub use live::{
    CachedLiveQuery, InsertPosition, InvalidateGuard, LiveAggregateOptions, LiveCacheOptions, LiveDocOptions, LiveInsertOptions,
    LiveMutation, LiveMutationStatus, LiveQuery, LiveQueryCache, LiveQueryOptions, LiveRow, LiveSearchOptions, LiveSession,
    LiveSessionOptions, LiveSnapshot, LiveStatus, LiveUpdateOptions, RetainGuard, DEFAULT_LIVE_CACHE_GRACE,
    DEFAULT_MAX_QUERIES_PER_SESSION,
};
pub use models::*;
pub use models_account::*;
pub use models_tenancy::*;
pub use models_tenancy_jobs::*;
pub use vector_search::{VectorSearchHit, VectorSearchOptions, VectorSearchRequest, VectorSearchResponse, VECTOR_SEARCH_MAX_LIMIT};
pub use pagination::{stream_cursor_pages, CursorPage, PageOptions};
pub use platform::{Analytics, Billing, CreateOAuthClientRequest, Databases, Discovery, OAuthClients};
pub use projects::{CreateApiKeyOptions, CreateDatabaseOptions, ListAuditLogsOptions, Projects, RemoveMemberOptions};
pub use query::QueryBuilder;
pub use queue::{
    DeadMessage, LeaseResult, Queue, QueueConfig, QueueDelivery, QueueMessage, QueueStats, ReceiveOptions, ReplayResult, SendOptions, SentMessage,
    DEFAULT_QUEUE_VISIBILITY, LEASE_LOST, MAX_QUEUE_ATTEMPTS, MAX_QUEUE_BATCH_MESSAGES, MAX_QUEUE_BODY_BYTES, MAX_QUEUE_RECEIVE_LIMIT,
    MAX_QUEUE_VISIBILITY, MAX_QUEUE_WAIT, MAX_RESOURCE_NAME_LENGTH,
};
pub use queue_consume::{ConsumeErrorHook, ConsumeOptions, RetryDelayHook, DEFAULT_CONSUME_BATCH, DEFAULT_CONSUME_WAIT, HANDLER_FAILED};
pub use tenancy::Tenancy;
pub use read_token::READ_TOKEN_HEADER;
pub use region_hint::REGIONS_HEADER;
pub use realtime::{
    ChangeEvent, ChangeSubscription, OverflowPolicy, SubscribeOptions, SubscriptionEvent, DEFAULT_MAX_EVENT_BYTES, MIN_MAX_EVENT_BYTES,
};
pub use schema::{CollectionSchema, FieldSpec, RelationSpec};
pub use token::{TokenFuture, TokenProvider, TokenRequest};
pub use transaction::TransactionBuilder;
pub use transport::{RequestOptions, TimeoutSetting, DEFAULT_MAX_ATTEMPTS, DEFAULT_TIMEOUT, NO_PROGRESS_TIMEOUT};
pub use unset::merge_unset_patch;
pub use webhook_sig::{verify_webhook_signature, VerifiedWebhookSignature, VerifyWebhookOptions, DEFAULT_WEBHOOK_TOLERANCE_SECONDS, WEBHOOK_SIGNATURE_HEADER};
pub use webhooks::{CreateWebhookRequest, ListDeliveriesOptions, UpdateWebhookRequest, Webhooks};
