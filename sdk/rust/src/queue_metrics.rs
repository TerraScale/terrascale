use serde::{Deserialize, Serialize};

use crate::error::{SdkError, SdkResult};
use crate::projects::Projects;
use crate::queue::Queue;
use crate::transport::{Call, RequestOptions};

#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub enum ProjectQueueSort {
    #[default]
    Problems,
    Depth,
    Throughput,
    Failures,
    Name,
}

impl ProjectQueueSort {
    pub const fn as_str(self) -> &'static str {
        match self {
            Self::Problems => "problems",
            Self::Depth => "depth",
            Self::Throughput => "throughput",
            Self::Failures => "failures",
            Self::Name => "name",
        }
    }
}

#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct ProjectQueueListOptions {
    pub limit: Option<u32>,
    pub cursor: Option<String>,
    pub database: Option<String>,
    pub search: Option<String>,
    pub sort: ProjectQueueSort,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct QueuePercentiles {
    pub p50_ms: Option<f64>,
    pub p95_ms: Option<f64>,
    pub p99_ms: Option<f64>,
    pub samples: i64,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct QueueMetricTotals {
    pub sent: i64,
    pub received: i64,
    pub acknowledged: i64,
    pub retried: i64,
    pub leases_expired: i64,
    pub dead_lettered: i64,
    pub replayed: i64,
    pub purged: i64,
    pub bytes_sent: i64,
    pub wait_ms: QueuePercentiles,
    pub process_ms: QueuePercentiles,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct QueueMetricsSeriesPoint {
    pub bucket_start: String,
    pub sent: i64,
    pub received: i64,
    pub acknowledged: i64,
    pub retried: i64,
    pub leases_expired: i64,
    pub dead_lettered: i64,
    pub replayed: i64,
    pub purged: i64,
    pub bytes_sent: i64,
    pub ready: i64,
    pub delayed: i64,
    pub in_flight: i64,
    pub dead: i64,
    pub oldest_ready_age_ms: Option<i64>,
    pub last_received_at: Option<String>,
    pub wait_ms: QueuePercentiles,
    pub process_ms: QueuePercentiles,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct QueueRankingItem {
    pub database: String,
    pub name: String,
    pub sent: i64,
    pub acknowledged: i64,
    pub retried: i64,
    pub leases_expired: i64,
    pub dead_lettered: i64,
    pub bytes_sent: i64,
    pub wait_p95_ms: Option<f64>,
    pub process_p95_ms: Option<f64>,
    pub ready: i64,
    pub dead: i64,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct ProjectQueueEntry {
    pub database: String,
    pub name: String,
    pub ready: i64,
    pub delayed: i64,
    pub in_flight: i64,
    pub dead: i64,
    pub oldest_ready_age_ms: Option<i64>,
    pub last_received_at: Option<String>,
    pub sent_24h: i64,
    pub received_24h: i64,
    pub acknowledged_24h: i64,
    pub retried_24h: i64,
    pub leases_expired_24h: i64,
    pub dead_lettered_24h: i64,
    pub replayed_24h: i64,
    pub purged_24h: i64,
    pub bytes_sent_24h: i64,
    pub wait_p95_ms: Option<f64>,
    pub process_p95_ms: Option<f64>,
    pub observed_at: String,
    pub sent_hourly_24h: Option<Vec<i64>>,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct ProjectQueueOther {
    pub sent_24h: i64,
    pub acknowledged_24h: i64,
    pub dead_lettered_24h: i64,
    pub ready: i64,
    pub delayed: i64,
    pub in_flight: i64,
    pub dead: i64,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct ProjectQueuesResponse {
    pub project_id: String,
    pub queues: Vec<ProjectQueueEntry>,
    pub next_cursor: Option<String>,
    pub observed_at: Option<String>,
    pub coverage: Option<serde_json::Value>,
    pub other: Option<ProjectQueueOther>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct ProjectQueueMetricsResponse {
    pub project_id: String,
    pub range: String,
    pub database: Option<String>,
    pub observed_at: Option<String>,
    pub totals: QueueMetricTotals,
    pub previous_totals: QueueMetricTotals,
    pub series: Vec<QueueMetricsSeriesPoint>,
    pub top_by_volume: Vec<QueueRankingItem>,
    pub top_by_failures: Vec<QueueRankingItem>,
    pub top_by_waiting_time: Vec<QueueRankingItem>,
    pub coverage: Option<serde_json::Value>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct QueueMetricsResponse {
    pub project_id: String,
    pub database: String,
    pub queue: String,
    pub range: String,
    pub observed_at: Option<String>,
    pub totals: QueueMetricTotals,
    pub previous_totals: QueueMetricTotals,
    pub series: Vec<QueueMetricsSeriesPoint>,
    pub coverage: Option<serde_json::Value>,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct QueueErrorGroup {
    pub signature: String,
    pub count: i64,
    pub first_seen_at: String,
    pub last_seen_at: String,
    pub example_message_id: String,
    pub example_error: Option<String>,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct QueueErrorsResponse {
    pub project_id: String,
    pub database: String,
    pub queue: String,
    pub scanned: i64,
    pub truncated: bool,
    pub groups: Vec<QueueErrorGroup>,
}

impl Projects {
    pub async fn list_queues(
        &self,
        project_id: &str,
        list: Option<&ProjectQueueListOptions>,
        options: Option<&RequestOptions>,
    ) -> SdkResult<ProjectQueuesResponse> {
        let mut call = Call::get(crate::path::path_of(&["projects", project_id, "queues"])?, options);
        if let Some(list) = list {
            if let Some(limit) = list.limit {
                if !(1..=100).contains(&limit) {
                    return Err(SdkError::validation_error("limit must be between 1 and 100."));
                }
                call.query.push(("limit", Some(limit.to_string())));
            }
            if let Some(cursor) = list.cursor.as_deref().filter(|c| !c.is_empty()) {
                call.query.push(("cursor", Some(cursor.to_owned())));
            }
            if let Some(database) = list.database.as_deref().filter(|d| !d.is_empty()) {
                call.query.push(("database", Some(database.to_owned())));
            }
            if let Some(search) = list.search.as_deref().filter(|s| !s.is_empty()) {
                call.query.push(("search", Some(search.to_owned())));
            }
            call.query.push(("sort", Some(list.sort.as_str().to_owned())));
        }
        self.transport_ref().json(call).await
    }

    pub async fn get_queue_metrics(
        &self,
        project_id: &str,
        range: &str,
        database: Option<&str>,
        options: Option<&RequestOptions>,
    ) -> SdkResult<ProjectQueueMetricsResponse> {
        if range.trim().is_empty() {
            return Err(SdkError::validation_error("range must not be empty."));
        }
        let mut call = Call::get(crate::path::path_of(&["projects", project_id, "queue-metrics"])?, options)
            .query("range", Some(range.to_owned()));
        if let Some(database) = database.filter(|d| !d.is_empty()) {
            call.query.push(("database", Some(database.to_owned())));
        }
        self.transport_ref().json(call).await
    }
}

impl Queue {
    pub async fn get_metrics(&self, range: &str, options: Option<&RequestOptions>) -> SdkResult<QueueMetricsResponse> {
        if range.trim().is_empty() {
            return Err(SdkError::validation_error("range must not be empty."));
        }
        let call = Call::get(self.action_path("metrics")?, options).query("range", Some(range.to_owned()));
        self.database().transport().json(call).await
    }

    pub async fn get_errors(&self, options: Option<&RequestOptions>) -> SdkResult<QueueErrorsResponse> {
        self.database().transport().json(Call::get(self.action_path("errors")?, options)).await
    }
}
