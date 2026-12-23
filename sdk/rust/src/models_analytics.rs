use serde::{Deserialize, Serialize};

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct AnalyticsRouteStat {
    pub kind: String,
    pub name: String,
    pub method: Option<String>,
    pub route: Option<String>,
    pub area: Option<String>,
    pub endpoint_group: String,
    pub requests: i64,
    pub errors: i64,
    pub p95_ms: f64,
    pub avg_ms: f64,
    pub latency_samples: i64,
    pub bytes_out: i64,
    pub recorded_from: Option<String>,
}
