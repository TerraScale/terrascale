pub(crate) mod cache;
pub(crate) mod optimistic;
pub(crate) mod session;
pub(crate) mod session_loop;
pub(crate) mod store;
pub(crate) mod view;
pub(crate) mod wire;

use reqwest::header::HeaderMap;
use serde::Serialize;
use serde_json::Value;
use std::time::Duration;

use crate::filter::FilterNode;
use crate::models::{AggregateRequest, IncludeSpec, SearchRequest, SortSpec};
use crate::redact::headers_debug;

pub use cache::{CachedLiveQuery, LiveQueryCache, RetainGuard, DEFAULT_LIVE_CACHE_GRACE, DEFAULT_MAX_QUERIES_PER_SESSION};
pub use cache::{canonical_key, InvalidateGuard, LiveCacheOptions};
pub use optimistic::{InsertPosition, LiveInsertOptions, LiveMutation, LiveMutationKind, LiveMutationStatus, LiveMutations};
pub use optimistic::{LiveTarget, LiveUpdateOptions, MutationState};
pub use session::LiveSession;
pub use store::{LiveRow, LiveSnapshot};
pub use view::LiveQuery;
pub use wire::{LiveWatermark, LiveWireError};

pub const DEFAULT_DEBOUNCE: Duration = Duration::from_millis(16);
pub const DEFAULT_SETTLE_TIMEOUT: Duration = Duration::from_secs(30);
pub const MAX_LIVE_BACKOFF: Duration = Duration::from_secs(30);

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum LiveStatus {
    Connecting,
    Live,
    Reconnecting,
    Error,
    Closed,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum LiveQueryKind {
    Query,
    Doc,
    Aggregate,
    Search,
}

#[derive(Clone)]
pub struct LiveSessionOptions {
    pub headers: HeaderMap,
    pub debounce: Duration,
    pub reconnect_delay: Duration,
    pub max_reconnect_delay: Duration,
    pub max_reconnect_attempts: Option<u32>,
    pub idle_timeout: Option<Duration>,
    pub max_event_bytes: usize,
    pub verify_digests: bool,
    pub settle_timeout: Duration,
    pub max_queries: usize,
}

headers_debug!(LiveSessionOptions {
    debounce, reconnect_delay, max_reconnect_delay, max_reconnect_attempts, idle_timeout, max_event_bytes, verify_digests, settle_timeout, max_queries
} headers { headers });

impl Default for LiveSessionOptions {
    fn default() -> Self {
        Self {
            headers: HeaderMap::new(),
            debounce: DEFAULT_DEBOUNCE,
            reconnect_delay: Duration::from_secs(1),
            max_reconnect_delay: MAX_LIVE_BACKOFF,
            max_reconnect_attempts: None,
            idle_timeout: Some(crate::realtime::DEFAULT_IDLE_TIMEOUT),
            max_event_bytes: crate::realtime::DEFAULT_MAX_EVENT_BYTES,
            verify_digests: true,
            settle_timeout: DEFAULT_SETTLE_TIMEOUT,
            max_queries: DEFAULT_MAX_QUERIES_PER_SESSION,
        }
    }
}

#[derive(Debug, Clone, Default, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct LiveQueryOptions {
    #[serde(skip)]
    pub name: Option<String>,
    #[serde(rename = "where", skip_serializing_if = "Option::is_none")]
    pub filter: Option<FilterNode>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub sort: Vec<SortSpec>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub include: Vec<IncludeSpec>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub select: Vec<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub limit: Option<u32>,
    pub total: bool,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct LiveDocOptions {
    #[serde(skip)]
    pub name: Option<String>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub include: Vec<IncludeSpec>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub select: Vec<String>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct LiveSearchOptions {
    #[serde(skip)]
    pub name: Option<String>,
    #[serde(rename = "where", skip_serializing_if = "Option::is_none")]
    pub filter: Option<FilterNode>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub limit: Option<u32>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub include: Vec<IncludeSpec>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub select: Vec<String>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct LiveAggregateOptions {
    #[serde(skip)]
    pub name: Option<String>,
    #[serde(flatten)]
    pub aggregate: AggregateRequest,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct LiveQueryInput {
    pub collection: String,
    #[serde(rename = "where", skip_serializing_if = "Option::is_none")]
    pub filter: Option<FilterNode>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub sort: Option<Vec<SortSpec>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub include: Option<Vec<IncludeSpec>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub select: Option<Vec<String>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub limit: Option<u32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub total: Option<bool>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub id: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub aggregate: Option<AggregateRequest>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub search: Option<SearchRequest>,
}

fn non_empty<T>(values: &[T]) -> Option<Vec<T>>
where
    T: Clone,
{
    if values.is_empty() {
        None
    } else {
        Some(values.to_vec())
    }
}

impl LiveQueryInput {
    pub fn query(collection: &str, options: &LiveQueryOptions) -> Self {
        Self {
            collection: collection.to_owned(),
            filter: options.filter.clone(),
            sort: non_empty(&options.sort),
            include: non_empty(&options.include),
            select: non_empty(&options.select),
            limit: options.limit,
            total: Some(options.total),
            ..Self::default()
        }
    }

    pub fn doc(collection: &str, id: &str, options: &LiveDocOptions) -> Self {
        Self {
            collection: collection.to_owned(),
            id: Some(id.to_owned()),
            include: non_empty(&options.include),
            select: non_empty(&options.select),
            ..Self::default()
        }
    }

    pub fn aggregate(collection: &str, options: &LiveAggregateOptions) -> Self {
        Self { collection: collection.to_owned(), aggregate: Some(options.aggregate.clone()), ..Self::default() }
    }

    pub fn search(collection: &str, query: &str, options: &LiveSearchOptions) -> Self {
        Self {
            collection: collection.to_owned(),
            search: Some(SearchRequest {
                query: query.to_owned(),
                limit: options.limit,
                filter: options.filter.clone(),
                include: non_empty(&options.include),
                select: non_empty(&options.select),
                ..SearchRequest::default()
            }),
            ..Self::default()
        }
    }

    pub fn to_value(&self) -> Value {
        serde_json::to_value(self).unwrap_or(Value::Null)
    }
}
