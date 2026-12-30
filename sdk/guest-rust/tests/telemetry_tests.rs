use std::cell::RefCell;
use std::collections::BTreeMap;
use std::fmt;
use std::rc::Rc;

use serde_json::{json, Value};
use terrascale_app::clients::telemetry::{
    self, capture_panic_message, reset_scope, script_tag, script_tag_with, set_tag, set_tags,
    CaptureOptions, MetricKind, TelemetryLevel,
};
use terrascale_app::exports::execute_frame;
use terrascale_app::frame::{Format, Frame};
use terrascale_app::host::{set_current_format, set_mock_handler, HostFn};
use terrascale_app::types::Request;

#[derive(Debug)]
struct InnerCause(&'static str);

impl fmt::Display for InnerCause {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(self.0)
    }
}

impl std::error::Error for InnerCause {}

#[derive(Debug)]
struct OuterError {
    msg: &'static str,
    inner: InnerCause,
}

impl fmt::Display for OuterError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(self.msg)
    }
}

impl std::error::Error for OuterError {
    fn source(&self) -> Option<&(dyn std::error::Error + 'static)> {
        Some(&self.inner)
    }
}

fn mock_ok(format: Format, result: Value) -> terrascale_app::Result<Vec<u8>> {
    Frame::from_meta(format, &json!({ "ok": true, "result": result }), Vec::new())?.encode()
}

#[test]
fn telemetry_captures_error_cause_chain_tags_events_metrics_and_caps() {
    set_current_format(Format::Json);
    reset_scope();
    let seen: Rc<RefCell<Vec<(HostFn, Value)>>> = Rc::new(RefCell::new(Vec::new()));
    let seen_clone = Rc::clone(&seen);
    set_mock_handler(Some(Box::new(move |host, raw| {
        let frame = Frame::decode(raw)?;
        let meta: Value = frame.decode_meta()?;
        let op = meta.get("op").and_then(Value::as_str).unwrap_or("");
        seen_clone.borrow_mut().push((host, meta.clone()));
        match op {
            "captureError" => mock_ok(frame.format, json!({ "id": "err-1" })),
            _ => mock_ok(frame.format, json!({})),
        }
    })));

    let t = telemetry::Telemetry;
    set_tag("tenant", "acme");
    set_tags([("route".to_owned(), "/checkout".to_owned())]);

    let outer = OuterError {
        msg: "payment failed",
        inner: InnerCause("socket closed"),
    };
    let opts = CaptureOptions::new()
        .level(TelemetryLevel::Warn)
        .fingerprint(["pay", "timeout"])
        .tag("step", "charge")
        .extra("orderId", json!("ord-1"));
    let id = t.capture_error_with(&outer, &opts);
    assert_eq!(id.as_deref(), Some("err-1"));

    t.event("checkout.started", Some(&json!({ "items": 2 })));
    t.count("orders.created", 1.0, None);
    t.gauge("cart.items", 3.0, None);
    let mut override_tags = BTreeMap::new();
    override_tags.insert("route".to_owned(), "/override".to_owned());
    t.distribution("checkout.ms", 42.5, Some(&override_tags));
    t.metric("bad.nan", MetricKind::Gauge, f64::NAN, None);

    for i in 0..60 {
        t.count(&format!("spam.{i}"), 1.0, None);
    }

    set_mock_handler(None);
    let calls = seen.borrow();
    assert_eq!(calls[0].0, HostFn::Telemetry);
    assert_eq!(calls[0].1["op"], "captureError");
    assert_eq!(calls[0].1["level"], "warn");
    assert!(calls[0].1["type"].as_str().unwrap_or("").contains("OuterError"));
    assert_eq!(calls[0].1["tags"]["tenant"], "acme");
    assert_eq!(calls[0].1["tags"]["route"], "/checkout");
    assert_eq!(calls[0].1["tags"]["step"], "charge");
    assert_eq!(calls[0].1["extra"]["causes"][0]["message"], "socket closed");

    assert_eq!(calls[1].1["op"], "event");
    assert_eq!(calls[1].1["name"], "checkout.started");
    assert_eq!(calls[2].1["kind"], "count");
    assert_eq!(calls[3].1["kind"], "gauge");
    assert_eq!(calls[4].1["kind"], "distribution");
    assert_eq!(calls[4].1["tags"]["route"], "/override");

    let metric_calls = calls.iter().filter(|(_, m)| m["op"] == "metric").count();
    assert_eq!(metric_calls, 50);

    assert_eq!(script_tag(), "<script defer src=\"/_ts/o.js\"></script>");
    assert_eq!(
        script_tag_with(Some("/_ts/o.js"), Some("abc\"def")),
        "<script defer src=\"/_ts/o.js\" nonce=\"abc&quot;def\"></script>"
    );
    assert_eq!(
        script_tag_with(Some("javascript:alert(1)"), None),
        "<script defer src=\"/_ts/o.js\"></script>"
    );
}

#[test]
fn telemetry_never_panics_when_host_fails() {
    reset_scope();
    set_mock_handler(Some(Box::new(|_host, _raw| {
        Err(terrascale_app::Error::internal("telemetry down"))
    })));
    let t = telemetry::Telemetry;
    let outer = OuterError {
        msg: "boom",
        inner: InnerCause("root"),
    };
    assert_eq!(t.capture_error(&outer), None);
    t.event("ev", None);
    t.count("c", 1.0, None);
    capture_panic_message("panic: oops", "http");
    set_mock_handler(None);

    let req_raw = Frame::from_meta(Format::Json, &Request::default(), Vec::new())
        .unwrap()
        .encode()
        .unwrap();
    let res = execute_frame(&req_raw, |_| {
        Err(terrascale_app::Error::internal("handler exploded"))
    });
    assert!(res.is_err());
}
