use std::cell::{Cell, RefCell};
use std::collections::BTreeMap;

use serde::{Deserialize, Serialize};
use serde_json::{Map, Value};

use crate::error::Error;
use crate::frame::{truncate_utf8, MAX_ERROR_TEXT};
use crate::host::{call_frame, HostFn};

const MAX_TELEMETRY_PER_KIND: u32 = 50;
const MAX_CAUSE_DEPTH: usize = 8;
const MAX_TYPE_LEN: usize = 128;
const MAX_STACK_LEN: usize = 16384;
const MAX_TAG_COUNT: usize = 20;
const MAX_TAG_KEY_LEN: usize = 32;
const MAX_TAG_VAL_LEN: usize = 64;
const MAX_METRIC_TAG_COUNT: usize = 8;
const MAX_NAME_LEN: usize = 64;
const MAX_FINGERPRINT_COUNT: usize = 16;
const MAX_FINGERPRINT_LEN: usize = 128;
const DEFAULT_SCRIPT_SRC: &str = "/_ts/o.js";

thread_local! {
    static ACTIVE_TAGS: RefCell<BTreeMap<String, String>> = const { RefCell::new(BTreeMap::new()) };
    static ERROR_COUNT: Cell<u32> = const { Cell::new(0) };
    static EVENT_COUNT: Cell<u32> = const { Cell::new(0) };
    static METRIC_COUNT: Cell<u32> = const { Cell::new(0) };
    static LAST_PANIC_LOCATION: RefCell<Option<String>> = const { RefCell::new(None) };
    static LAST_PANIC_MESSAGE: RefCell<Option<String>> = const { RefCell::new(None) };
    static PANIC_CAPTURED: Cell<bool> = const { Cell::new(false) };
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum TelemetryLevel {
    Error,
    Warn,
}

impl TelemetryLevel {
    pub const fn as_str(self) -> &'static str {
        match self {
            Self::Error => "error",
            Self::Warn => "warn",
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum MetricKind {
    Count,
    Gauge,
    Distribution,
}

impl MetricKind {
    pub const fn as_str(self) -> &'static str {
        match self {
            Self::Count => "count",
            Self::Gauge => "gauge",
            Self::Distribution => "distribution",
        }
    }
}

#[derive(Debug, Clone, Default)]
pub struct CaptureOptions {
    pub level: Option<TelemetryLevel>,
    pub fingerprint: Vec<String>,
    pub tags: BTreeMap<String, String>,
    pub extra: Map<String, Value>,
    pub error_type: Option<String>,
    pub stack: Option<String>,
}

impl CaptureOptions {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn level(mut self, level: TelemetryLevel) -> Self {
        self.level = Some(level);
        self
    }

    pub fn fingerprint<I, S>(mut self, parts: I) -> Self
    where
        I: IntoIterator<Item = S>,
        S: Into<String>,
    {
        self.fingerprint = parts
            .into_iter()
            .take(MAX_FINGERPRINT_COUNT)
            .map(|p| truncate_utf8(&p.into(), MAX_FINGERPRINT_LEN))
            .collect();
        self
    }

    pub fn tag(mut self, key: impl Into<String>, value: impl Into<String>) -> Self {
        let k = truncate_utf8(key.into().trim(), MAX_TAG_KEY_LEN);
        if !k.is_empty() && (self.tags.contains_key(&k) || self.tags.len() < MAX_TAG_COUNT) {
            self.tags.insert(k, truncate_utf8(&value.into(), MAX_TAG_VAL_LEN));
        }
        self
    }

    pub fn extra(mut self, key: impl Into<String>, value: Value) -> Self {
        self.extra.insert(key.into(), value);
        self
    }

    pub fn error_type(mut self, error_type: impl Into<String>) -> Self {
        self.error_type = Some(error_type.into());
        self
    }

    pub fn stack(mut self, stack: impl Into<String>) -> Self {
        self.stack = Some(stack.into());
        self
    }
}

pub fn reset_scope() {
    ACTIVE_TAGS.with(|cell| cell.borrow_mut().clear());
    ERROR_COUNT.with(|cell| cell.set(0));
    EVENT_COUNT.with(|cell| cell.set(0));
    METRIC_COUNT.with(|cell| cell.set(0));
    LAST_PANIC_LOCATION.with(|cell| *cell.borrow_mut() = None);
    LAST_PANIC_MESSAGE.with(|cell| *cell.borrow_mut() = None);
    PANIC_CAPTURED.with(|cell| cell.set(false));
}

pub fn record_panic_location(location: Option<String>) {
    LAST_PANIC_LOCATION.with(|cell| {
        *cell.borrow_mut() = location;
    });
}

pub fn take_panic_location() -> Option<String> {
    LAST_PANIC_LOCATION.with(|cell| cell.borrow_mut().take())
}

pub fn record_panic_message(message: Option<String>) {
    LAST_PANIC_MESSAGE.with(|cell| {
        *cell.borrow_mut() = message;
    });
}

pub fn take_panic_message() -> Option<String> {
    LAST_PANIC_MESSAGE.with(|cell| cell.borrow_mut().take())
}

pub fn set_tag(key: impl Into<String>, value: impl Into<String>) {
    let raw_key = key.into();
    let clean_key = truncate_utf8(raw_key.trim(), MAX_TAG_KEY_LEN);
    if clean_key.is_empty() {
        return;
    }
    let clean_val = truncate_utf8(&value.into(), MAX_TAG_VAL_LEN);
    ACTIVE_TAGS.with(|cell| {
        let mut map = cell.borrow_mut();
        if map.contains_key(&clean_key) || map.len() < MAX_TAG_COUNT {
            map.insert(clean_key, clean_val);
        }
    });
}

pub fn set_tags<I, K, V>(tags: I)
where
    I: IntoIterator<Item = (K, V)>,
    K: Into<String>,
    V: Into<String>,
{
    for (k, v) in tags {
        set_tag(k, v);
    }
}

fn merge_tags(
    overrides: Option<&BTreeMap<String, String>>,
    max_count: usize,
) -> Option<BTreeMap<String, String>> {
    let mut merged: BTreeMap<String, String> = ACTIVE_TAGS.with(|cell| {
        cell.borrow()
            .iter()
            .take(max_count)
            .map(|(k, v)| (k.clone(), v.clone()))
            .collect()
    });
    if let Some(extra) = overrides {
        for (k, v) in extra {
            let clean_key = truncate_utf8(k.trim(), MAX_TAG_KEY_LEN);
            if clean_key.is_empty() {
                continue;
            }
            if !merged.contains_key(&clean_key) && merged.len() >= max_count {
                break;
            }
            merged.insert(clean_key, truncate_utf8(v, MAX_TAG_VAL_LEN));
        }
    }
    if merged.is_empty() {
        None
    } else {
        Some(merged)
    }
}

fn reserve_slot(counter: &'static std::thread::LocalKey<Cell<u32>>) -> bool {
    counter.with(|cell| {
        let current = cell.get();
        if current >= MAX_TELEMETRY_PER_KIND {
            return false;
        }
        cell.set(current + 1);
        true
    })
}

fn escape_attr(value: &str) -> String {
    let mut out = String::with_capacity(value.len());
    for ch in value.chars() {
        match ch {
            '&' => out.push_str("&amp;"),
            '<' => out.push_str("&lt;"),
            '>' => out.push_str("&gt;"),
            '"' => out.push_str("&quot;"),
            '\'' => out.push_str("&#39;"),
            c => out.push(c),
        }
    }
    out
}

fn safe_script_src(src: Option<&str>) -> &str {
    match src.map(str::trim) {
        Some(s) if s.starts_with('/') && !s.starts_with("//") => s,
        Some(s) if s.starts_with("https://") => s,
        _ => DEFAULT_SCRIPT_SRC,
    }
}

#[derive(Default)]
pub struct AutoUpdateOptions<'a> {
    pub idle: Option<u32>,
    pub every: Option<u32>,
    pub nonce: Option<&'a str>,
}

pub fn auto_update_script(request: &crate::Request, options: AutoUpdateOptions<'_>) -> String {
    let mount = crate::escape_html(request.mount.trim_end_matches('/'));
    let mut tag = format!(r#"<script defer src="{mount}/_ts/u.js""#);
    if let Some(idle) = options.idle {
        tag.push_str(&format!(r#" data-idle="{idle}""#));
    }
    if let Some(every) = options.every {
        tag.push_str(&format!(r#" data-every="{every}""#));
    }
    if let Some(nonce) = options.nonce {
        tag.push_str(&format!(r#" nonce="{}""#, crate::escape_html(nonce)));
    }
    tag + "></script>"
}

pub const fn script_tag() -> &'static str {
    "<script defer src=\"/_ts/o.js\"></script>"
}

pub fn script_tag_with(src: Option<&str>, nonce: Option<&str>) -> String {
    let clean_src = escape_attr(safe_script_src(src));
    match nonce.map(str::trim).filter(|s| !s.is_empty()) {
        Some(n) => format!("<script defer src=\"{}\" nonce=\"{}\"></script>", clean_src, escape_attr(n)),
        None => format!("<script defer src=\"{}\"></script>", clean_src),
    }
}

fn send_capture(
    error_type: &str,
    message: &str,
    stack: Option<String>,
    level: TelemetryLevel,
    fingerprint: &[String],
    tags: Option<BTreeMap<String, String>>,
    extra: Option<Map<String, Value>>,
) -> Option<String> {
    if !reserve_slot(&ERROR_COUNT) {
        return None;
    }
    #[derive(Serialize)]
    #[serde(rename_all = "camelCase")]
    struct CaptureReq<'a> {
        op: &'static str,
        #[serde(rename = "type")]
        error_type: String,
        message: String,
        #[serde(skip_serializing_if = "Option::is_none")]
        stack: Option<String>,
        level: &'static str,
        #[serde(skip_serializing_if = "slice_is_empty")]
        fingerprint: &'a [String],
        #[serde(skip_serializing_if = "Option::is_none")]
        tags: Option<BTreeMap<String, String>>,
        #[serde(skip_serializing_if = "Option::is_none")]
        extra: Option<Map<String, Value>>,
    }
    #[derive(Deserialize)]
    struct CaptureRes {
        #[serde(default)]
        id: Option<String>,
    }
    let req = CaptureReq {
        op: "captureError",
        error_type: truncate_utf8(error_type, MAX_TYPE_LEN),
        message: truncate_utf8(message, MAX_ERROR_TEXT),
        stack: stack.map(|s| truncate_utf8(&s, MAX_STACK_LEN)).filter(|s| !s.is_empty()),
        level: level.as_str(),
        fingerprint,
        tags,
        extra: extra.filter(|m| !m.is_empty()),
    };
    match call_frame::<CaptureReq<'_>, CaptureRes>(HostFn::Telemetry, &req, &[]) {
        Ok((Some(res), _)) => res.id,
        _ => None,
    }
}

fn slice_is_empty<T>(items: &&[T]) -> bool {
    items.is_empty()
}

fn collect_causes(mut current: Option<&(dyn std::error::Error + 'static)>) -> (String, Vec<Value>) {
    let mut stack = String::new();
    let mut causes = Vec::new();
    let mut depth = 0;
    while let Some(source) = current {
        if depth >= MAX_CAUSE_DEPTH {
            break;
        }
        let kind = truncate_utf8(std::any::type_name_of_val(source), MAX_TYPE_LEN);
        let msg = truncate_utf8(&source.to_string(), MAX_ERROR_TEXT);
        if !stack.is_empty() {
            stack.push('\n');
        }
        stack.push_str("Caused by: ");
        stack.push_str(&kind);
        stack.push_str(": ");
        stack.push_str(&msg);
        let mut entry = Map::new();
        entry.insert("type".to_owned(), Value::String(kind));
        entry.insert("message".to_owned(), Value::String(msg));
        causes.push(Value::Object(entry));
        current = source.source();
        depth += 1;
    }
    (stack, causes)
}

pub fn capture_unhandled_error(err: &Error, trigger: &str) {
    let mut extra = Map::new();
    extra.insert("unhandled".to_owned(), Value::Bool(true));
    extra.insert("trigger".to_owned(), Value::String(trigger.to_owned()));
    let (cause_stack, causes) = collect_causes(std::error::Error::source(err));
    if !causes.is_empty() {
        extra.insert("causes".to_owned(), Value::Array(causes));
    }
    let stack = if cause_stack.is_empty() {
        None
    } else {
        Some(cause_stack)
    };
    let error_type = match err {
        Error::Panic(_) => "Panic".to_owned(),
        _ => format!("Error::{}", err.code()),
    };
    let _ = send_capture(
        &error_type,
        err.message(),
        stack,
        TelemetryLevel::Error,
        &[],
        merge_tags(None, MAX_TAG_COUNT),
        Some(extra),
    );
}

pub fn capture_panic_message(message: &str, trigger: &str) {
    let already = PANIC_CAPTURED.with(|cell| {
        if cell.get() {
            true
        } else {
            cell.set(true);
            false
        }
    });
    if already {
        return;
    }
    let location = take_panic_location();
    let mut extra = Map::new();
    extra.insert("unhandled".to_owned(), Value::Bool(true));
    extra.insert("panic".to_owned(), Value::Bool(true));
    extra.insert("trigger".to_owned(), Value::String(trigger.to_owned()));
    let stack = location.map(|loc| format!("panic at {}", loc));
    let _ = send_capture(
        "Panic",
        message,
        stack,
        TelemetryLevel::Error,
        &[],
        merge_tags(None, MAX_TAG_COUNT),
        Some(extra),
    );
}

#[derive(Debug, Clone, Copy, Default)]
pub struct Telemetry;

impl Telemetry {
    pub fn capture_error<E: std::error::Error + ?Sized + 'static>(
        &self,
        error: &E,
    ) -> Option<String> {
        self.capture_error_with(error, &CaptureOptions::default())
    }

    pub fn capture_error_with<E: std::error::Error + ?Sized + 'static>(
        &self,
        error: &E,
        options: &CaptureOptions,
    ) -> Option<String> {
        let error_type = options
            .error_type
            .as_deref()
            .filter(|s| !s.is_empty())
            .unwrap_or_else(|| std::any::type_name_of_val(error));
        let message = error.to_string();
        let (cause_stack, causes) = collect_causes(error.source());
        let stack = match (&options.stack, cause_stack.is_empty()) {
            (Some(base), false) => Some(format!("{}\n{}", base, cause_stack)),
            (Some(base), true) => Some(base.clone()),
            (None, false) => Some(cause_stack),
            (None, true) => None,
        };
        let mut extra = options.extra.clone();
        if !causes.is_empty() {
            extra.insert("causes".to_owned(), Value::Array(causes));
        }
        let level = options.level.unwrap_or(TelemetryLevel::Error);
        send_capture(
            error_type,
            &message,
            stack,
            level,
            &options.fingerprint,
            merge_tags(Some(&options.tags), MAX_TAG_COUNT),
            Some(extra),
        )
    }

    pub fn capture_message(
        &self,
        error_type: &str,
        message: &str,
        options: &CaptureOptions,
    ) -> Option<String> {
        let level = options.level.unwrap_or(TelemetryLevel::Error);
        let et = options
            .error_type
            .as_deref()
            .filter(|s| !s.is_empty())
            .unwrap_or(error_type);
        send_capture(
            et,
            message,
            options.stack.clone(),
            level,
            &options.fingerprint,
            merge_tags(Some(&options.tags), MAX_TAG_COUNT),
            Some(options.extra.clone()),
        )
    }

    pub fn event(&self, name: &str, properties: Option<&Value>) {
        let clean = truncate_utf8(name.trim(), MAX_NAME_LEN);
        if clean.is_empty() || !reserve_slot(&EVENT_COUNT) {
            return;
        }
        #[derive(Serialize)]
        struct EventReq<'a> {
            op: &'static str,
            name: String,
            #[serde(skip_serializing_if = "Option::is_none")]
            properties: Option<&'a Value>,
        }
        let req = EventReq {
            op: "event",
            name: clean,
            properties,
        };
        let _ = call_frame::<EventReq<'_>, Value>(HostFn::Telemetry, &req, &[]);
    }

    pub fn metric(
        &self,
        name: &str,
        kind: MetricKind,
        value: f64,
        tags: Option<&BTreeMap<String, String>>,
    ) {
        let clean = truncate_utf8(&name.trim().to_ascii_lowercase(), MAX_NAME_LEN);
        if clean.is_empty()
            || !value.is_finite()
            || (kind == MetricKind::Count && value < 0.0)
            || !reserve_slot(&METRIC_COUNT)
        {
            return;
        }
        #[derive(Serialize)]
        struct MetricReq {
            op: &'static str,
            name: String,
            kind: &'static str,
            value: f64,
            #[serde(skip_serializing_if = "Option::is_none")]
            tags: Option<BTreeMap<String, String>>,
        }
        let req = MetricReq {
            op: "metric",
            name: clean,
            kind: kind.as_str(),
            value,
            tags: merge_tags(tags, MAX_METRIC_TAG_COUNT),
        };
        let _ = call_frame::<MetricReq, Value>(HostFn::Telemetry, &req, &[]);
    }

    pub fn count(&self, name: &str, value: f64, tags: Option<&BTreeMap<String, String>>) {
        self.metric(name, MetricKind::Count, value, tags);
    }

    pub fn gauge(&self, name: &str, value: f64, tags: Option<&BTreeMap<String, String>>) {
        self.metric(name, MetricKind::Gauge, value, tags);
    }

    pub fn distribution(&self, name: &str, value: f64, tags: Option<&BTreeMap<String, String>>) {
        self.metric(name, MetricKind::Distribution, value, tags);
    }

    pub fn set_tag(&self, key: impl Into<String>, value: impl Into<String>) {
        set_tag(key, value);
    }

    pub fn set_tags<I, K, V>(&self, tags: I)
    where
        I: IntoIterator<Item = (K, V)>,
        K: Into<String>,
        V: Into<String>,
    {
        set_tags(tags);
    }

    pub fn script_tag(&self) -> &'static str {
        script_tag()
    }

    pub fn script_tag_with(&self, src: Option<&str>, nonce: Option<&str>) -> String {
        script_tag_with(src, nonce)
    }
}

impl Telemetry {
    pub fn span<T, E>(
        &self,
        name: &str,
        run: impl FnOnce() -> Result<T, E>,
    ) -> Result<T, E> {
        struct Span<'a>(&'a str, std::time::Instant, bool);
        impl Drop for Span<'_> {
            fn drop(&mut self) {
                let us = self.1.elapsed().as_micros() as u64;
                let mut req = serde_json::json!({
                    "op": "span", "name": self.0, "startAgoUs": us, "durationUs": us
                });
                if self.2 || std::thread::panicking() {
                    req["attributes"] = serde_json::json!({"error": "true"});
                }
                let _ = call_frame::<Value, Value>(HostFn::Telemetry, &req, &[]);
            }
        }
        let mut span = Span(name, std::time::Instant::now(), false);
        let result = run();
        span.2 = result.is_err();
        result
    }
}
