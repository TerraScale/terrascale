use serde::ser::SerializeMap;
use serde::{Deserialize, Serialize, Serializer};
use serde_json::Value;
use std::collections::HashSet;
use std::time::{Instant, SystemTime, UNIX_EPOCH};

pub type BenchError = String;
pub type BenchResult<T> = Result<T, BenchError>;

#[derive(Debug, Clone, Deserialize)]
pub struct Workload {
    pub categories: i64,
    pub real: Value,
    pub micro: Value,
}

impl Workload {
    pub fn real(&self, bench: &str, key: &str) -> i64 {
        self.real
            .get(bench)
            .and_then(|b| b.get(key))
            .and_then(Value::as_i64)
            .unwrap_or(0)
    }

    pub fn micro(&self, bench: &str, key: &str) -> i64 {
        self.micro
            .get(bench)
            .and_then(|b| b.get(key))
            .and_then(Value::as_i64)
            .unwrap_or(0)
    }
}

#[derive(Debug, Clone, Deserialize)]
pub struct FixtureFile {
    pub file: String,
    #[serde(default)]
    pub frames: u64,
    #[serde(default)]
    pub deltas: u64,
    #[serde(default)]
    pub rows: u64,
    #[serde(default)]
    pub query: String,
    #[serde(default)]
    pub collection: String,
    #[serde(default, rename = "finalRows")]
    pub final_rows: u64,
}

#[derive(Debug, Clone, Deserialize)]
pub struct Manifest {
    pub sse: FixtureFile,
    pub live: FixtureFile,
    pub aggregate: FixtureFile,
    pub bookmarks: FixtureFile,
}

#[derive(Debug, Clone)]
pub struct BenchEnv {
    pub url: String,
    pub api_key: String,
    pub project_id: String,
    pub database: String,
    pub collection: String,
    pub fixtures: String,
    pub workload: Workload,
    pub sdk: String,
    pub only: HashSet<String>,
}

fn required(name: &str) -> BenchResult<String> {
    match std::env::var(name) {
        Ok(value) if !value.is_empty() => Ok(value),
        _ => Err(format!("missing environment variable {name}")),
    }
}

impl BenchEnv {
    pub fn read() -> BenchResult<Self> {
        let workload_path = required("TS_BENCH_WORKLOAD")?;
        let text = std::fs::read_to_string(&workload_path)
            .map_err(|e| format!("read {workload_path}: {e}"))?;
        let workload: Workload =
            serde_json::from_str(&text).map_err(|e| format!("parse {workload_path}: {e}"))?;
        let only = std::env::var("TS_BENCH_ONLY")
            .unwrap_or_default()
            .split(',')
            .map(|s| s.trim().to_string())
            .filter(|s| !s.is_empty())
            .collect();
        Ok(Self {
            url: required("TS_URL")?,
            api_key: required("TS_KEY")?,
            project_id: required("TS_PROJECT")?,
            database: required("TS_DB")?,
            collection: required("TS_COLLECTION")?,
            fixtures: required("TS_BENCH_FIXTURES")?,
            workload,
            sdk: std::env::var("TS_BENCH_SDK")
                .ok()
                .filter(|s| !s.is_empty())
                .unwrap_or_else(|| "rust".to_string()),
            only,
        })
    }

    pub fn wants(&self, name: &str) -> bool {
        self.only.is_empty() || self.only.contains(name)
    }

    pub fn categories(&self) -> i64 {
        self.workload.categories
    }

    pub fn manifest(&self) -> BenchResult<Manifest> {
        let path = std::path::Path::new(&self.fixtures).join("manifest.json");
        let text =
            std::fs::read_to_string(&path).map_err(|e| format!("read {}: {e}", path.display()))?;
        serde_json::from_str(&text).map_err(|e| format!("parse manifest: {e}"))
    }
}

#[derive(Debug, Clone, Default)]
pub struct Extra(pub Vec<(String, Value)>);

impl Extra {
    pub fn new() -> Self {
        Self(Vec::new())
    }

    pub fn with(mut self, key: &str, value: impl Into<Value>) -> Self {
        self.0.push((key.to_string(), value.into()));
        self
    }
}

impl Serialize for Extra {
    fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        let mut map = serializer.serialize_map(Some(self.0.len()))?;
        for (key, value) in &self.0 {
            map.serialize_entry(key, value)?;
        }
        map.end()
    }
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct BenchRow {
    pub name: String,
    pub kind: &'static str,
    pub status: &'static str,
    pub ops: u64,
    pub total_ms: f64,
    pub ops_per_sec: f64,
    pub unit: String,
    pub p50_ms: Option<f64>,
    pub p95_ms: Option<f64>,
    pub p99_ms: Option<f64>,
    pub mb_per_sec: Option<f64>,
    pub extra: Extra,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub error: Option<String>,
}

#[derive(Debug, Clone, Serialize)]
pub struct E2eStep {
    pub name: String,
    pub ok: bool,
    pub ms: f64,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub detail: Option<String>,
}

#[derive(Debug, Clone, Serialize)]
pub struct E2eSummary {
    pub passed: usize,
    pub failed: usize,
    pub steps: Vec<E2eStep>,
}

#[derive(Debug, Clone, Serialize)]
pub struct Runtime {
    pub name: &'static str,
    pub version: String,
    pub platform: &'static str,
    pub arch: &'static str,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct RunnerReport {
    pub sdk: String,
    pub suite: &'static str,
    pub runtime: Runtime,
    pub started_at: String,
    pub finished_at: String,
    pub benchmarks: Vec<BenchRow>,
    pub e2e: Option<E2eSummary>,
}

pub fn round(value: f64, digits: i32) -> f64 {
    let factor = 10f64.powi(digits);
    (value * factor).round() / factor
}

pub fn percentile(sorted: &[f64], p: f64) -> f64 {
    if sorted.is_empty() {
        return 0.0;
    }
    let rank = ((p / 100.0) * sorted.len() as f64).ceil() as i64 - 1;
    let index = rank.clamp(0, sorted.len() as i64 - 1) as usize;
    sorted.get(index).copied().unwrap_or(0.0)
}

pub struct Latency<'a> {
    pub name: &'a str,
    pub kind: &'static str,
    pub samples: Vec<f64>,
    pub total_ms: f64,
    pub ops: u64,
    pub unit: &'a str,
    pub extra: Extra,
    pub bytes: Option<u64>,
}

pub fn latency_result(input: Latency<'_>) -> BenchRow {
    let mut sorted = input.samples;
    sorted.sort_by(f64::total_cmp);
    let has = !sorted.is_empty();
    let pick = |p: f64| {
        if has {
            Some(round(percentile(&sorted, p), 4))
        } else {
            None
        }
    };
    BenchRow {
        name: input.name.to_string(),
        kind: input.kind,
        status: "ok",
        ops: input.ops,
        total_ms: round(input.total_ms, 3),
        ops_per_sec: round(input.ops as f64 / (input.total_ms / 1000.0), 1),
        unit: input.unit.to_string(),
        p50_ms: pick(50.0),
        p95_ms: pick(95.0),
        p99_ms: pick(99.0),
        mb_per_sec: input
            .bytes
            .map(|b| round(b as f64 / (1024.0 * 1024.0) / (input.total_ms / 1000.0), 2)),
        extra: input.extra,
        error: None,
    }
}

pub fn failed_result(name: &str, kind: &'static str, error: &str) -> BenchRow {
    BenchRow {
        name: name.to_string(),
        kind,
        status: "failed",
        ops: 0,
        total_ms: 0.0,
        ops_per_sec: 0.0,
        unit: "ops".to_string(),
        p50_ms: None,
        p95_ms: None,
        p99_ms: None,
        mb_per_sec: None,
        extra: Extra::new(),
        error: Some(error.to_string()),
    }
}

pub fn ms_since(start: Instant) -> f64 {
    start.elapsed().as_secs_f64() * 1000.0
}

pub fn ms_between(start: Instant, end: Instant) -> f64 {
    end.saturating_duration_since(start).as_secs_f64() * 1000.0
}

pub fn check(condition: bool, message: impl FnOnce() -> String) -> BenchResult<()> {
    if condition {
        Ok(())
    } else {
        Err(message())
    }
}

pub fn log(message: &str) {
    eprintln!("{message}");
}

pub fn runtime() -> Runtime {
    Runtime {
        name: "rust",
        version: rustc_version(),
        platform: std::env::consts::OS,
        arch: std::env::consts::ARCH,
    }
}

fn rustc_version() -> String {
    std::process::Command::new("rustc")
        .arg("--version")
        .output()
        .ok()
        .and_then(|out| String::from_utf8(out.stdout).ok())
        .and_then(|text| text.split_whitespace().nth(1).map(str::to_string))
        .unwrap_or_else(|| "unknown".to_string())
}

pub fn now_iso() -> String {
    let now = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default();
    let secs = now.as_secs();
    let millis = now.subsec_millis();
    let days = (secs / 86_400) as i64;
    let rem = secs % 86_400;
    let (year, month, day) = civil_from_days(days);
    format!(
        "{year:04}-{month:02}-{day:02}T{:02}:{:02}:{:02}.{millis:03}Z",
        rem / 3600,
        (rem % 3600) / 60,
        rem % 60
    )
}

fn civil_from_days(z: i64) -> (i64, i64, i64) {
    let z = z + 719_468;
    let era = z.div_euclid(146_097);
    let doe = z.rem_euclid(146_097);
    let yoe = (doe - doe / 1460 + doe / 36_524 - doe / 146_096) / 365;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let day = doy - (153 * mp + 2) / 5 + 1;
    let month = if mp < 10 { mp + 3 } else { mp - 9 };
    (yoe + era * 400 + i64::from(month <= 2), month, day)
}

pub fn emit(report: &RunnerReport) {
    match serde_json::to_string(report) {
        Ok(json) => println!("@@RESULT {json}"),
        Err(error) => eprintln!("failed to encode report: {error}"),
    }
}
