use reqwest::header::{HeaderMap, HeaderValue};
use serde_json::json;

use crate::bookmark::{BookmarkTracker, CausalBookmark};
use crate::error::{categorize_status, ErrorCategory, ErrorKind, SdkError};
use crate::http_error::http_error;
use crate::path::{encode_component, form_body, path_of, scoped_path, segment_problem};
use crate::ulid::{format_iso_millis, ulid, ulid_at};
use crate::unset::{encode_patch, merge_unset_fields, merge_unset_patch};
use crate::webhook_sig::{compute_webhook_signature, parse_webhook_signature, to_hex, verify_webhook_signature, VerifyWebhookOptions};

#[test]
fn categorizes_statuses() {
    assert_eq!(categorize_status(422), ErrorCategory::Validation);
    assert_eq!(categorize_status(429), ErrorCategory::RateLimited);
    assert_eq!(categorize_status(503), ErrorCategory::ServiceUnavailable);
    assert_eq!(categorize_status(502), ErrorCategory::Server);
    assert_eq!(categorize_status(404), ErrorCategory::NotFound);
    assert_eq!(categorize_status(418), ErrorCategory::Unexpected);
}

#[test]
fn retryability_follows_operation_idempotency() {
    let busy = SdkError::new(ErrorKind::Http, "busy", "x", Some(503));
    assert!(!busy.is_retryable());
    assert!(busy.clone().classify(false).is_outcome_unknown());
    assert!(busy.classify(true).is_retryable());
    assert!(SdkError::connection_failed("refused").is_retryable());
    assert!(!SdkError::connection_failed("refused").is_outcome_unknown());
    assert!(SdkError::new(ErrorKind::Http, "rate_limited", "x", Some(429)).is_retryable());
    assert!(!SdkError::timeout(5).is_retryable());
    assert!(SdkError::timeout(5).classify(true).is_retryable());
    assert!(!SdkError::network("reset").classify(false).is_retryable());
    assert!(!SdkError::new(ErrorKind::Http, "server_error", "x", Some(500)).classify(true).is_retryable());
    assert!(!SdkError::new(ErrorKind::Http, "bad", "x", Some(400)).classify(true).is_retryable());
    assert!(!SdkError::validation_error("x").is_retryable());
}

#[test]
fn http_error_reads_json_body_request_id_and_retry_after() {
    let mut headers = HeaderMap::new();
    headers.insert("x-request-id", HeaderValue::from_static("req-1"));
    headers.insert("retry-after", HeaderValue::from_static("7"));
    let body = br#"{"code":"rate_limited","message":"Slow down"}"#;
    let error = http_error(reqwest::StatusCode::TOO_MANY_REQUESTS, &headers, body);
    assert_eq!(error.code, "rate_limited");
    assert_eq!(error.message, "Slow down");
    assert_eq!(error.request_id.as_deref(), Some("req-1"));
    assert_eq!(error.retry_after_seconds, Some(7));
    assert_eq!(error.status, Some(429));
}

#[test]
fn http_error_extracts_html_title() {
    let error = http_error(reqwest::StatusCode::BAD_GATEWAY, &HeaderMap::new(), b"<html><title>Bad Gateway</title></html>");
    assert!(error.message.ends_with("Bad Gateway"));
    assert!(error.classify(true).is_retryable());
}

#[test]
fn bookmark_parse_and_ordering() {
    let a = CausalBookmark::parse("node:a:5:100").unwrap();
    assert_eq!(a.origin_node, "node:a");
    assert_eq!((a.seq, a.hlc), (5, 100));
    let b = CausalBookmark::parse("node:b:6:100").unwrap();
    let c = CausalBookmark::parse("node:a:1:101").unwrap();
    assert!(b.is_newer_than(Some(&a)));
    assert!(c.is_newer_than(Some(&b)));
    assert!(!a.is_newer_than(Some(&c)));
    assert!(CausalBookmark::parse("x:1:z").is_none());
    assert!(CausalBookmark::parse(":1:2").is_none());
}

#[test]
fn tracker_only_moves_forward() {
    let tracker = BookmarkTracker::new(None);
    assert!(tracker.observe("n:1:10"));
    assert!(!tracker.observe("n:1:10"));
    assert!(!tracker.observe("n:9:9"));
    assert!(tracker.observe("n:2:10"));
    assert!(!tracker.observe("garbage"));
    assert_eq!(tracker.get().as_deref(), Some("n:2:10"));
    let detached = tracker.detached();
    detached.observe("n:3:11");
    assert_eq!(tracker.get().as_deref(), Some("n:2:10"));
}

#[test]
fn path_validation_and_encoding() {
    assert_eq!(encode_component("a b/c?é"), "a%20b%2Fc%3F%C3%A9");
    assert_eq!(path_of(&["databases", "x y"]).unwrap(), "/databases/x%20y");
    assert!(path_of(&["databases", ".."]).is_err());
    assert!(path_of(&["databases", ""]).is_err());
    assert!(segment_problem("a\\b").is_some());
    assert!(segment_problem("a\u{7f}").is_some());
    assert!(scoped_path(Some("p1"), &["files"]).unwrap().starts_with("/projects/p1/"));
    assert_eq!(form_body(&[("a", Some("x y")), ("b", None), ("c", Some("&"))]), "a=x+y&c=%26");
}

#[test]
fn merge_unset_fields_validates_and_dedupes() {
    let merged = merge_unset_fields(Some(&json!(["a", "b"])), &["b".into(), "c".into()]).unwrap();
    assert_eq!(merged, vec!["a", "b", "c"]);
    assert!(merge_unset_fields(Some(&json!("a")), &[]).is_err());
    assert!(merge_unset_fields(Some(&json!([1])), &[]).is_err());
    assert!(merge_unset_fields(None, &["  ".into()]).is_err());
}

#[test]
fn merge_unset_patch_and_encode_patch() {
    let patch = json!({"title": "x", "$unset": ["old"]});
    let map = patch.as_object().unwrap().clone();
    let merged = merge_unset_patch(map.clone(), &["other".into()]).unwrap();
    assert_eq!(merged["$unset"], json!(["old", "other"]));
    let unchanged = merge_unset_patch(map.clone(), &[]).unwrap();
    assert_eq!(unchanged, map);
    let bytes = encode_patch(&json!({"a": 1}), &["b".into()], "patch").unwrap();
    let value: serde_json::Value = serde_json::from_slice(&bytes).unwrap();
    assert_eq!(value, json!({"a": 1, "$unset": ["b"]}));
    assert!(encode_patch(&json!([1]), &[], "patch").is_err());
}

#[test]
fn webhook_signature_round_trip_and_failures() {
    let secret = "whsec";
    let payload = br#"{"event":"x"}"#;
    let signature = to_hex(&compute_webhook_signature(secret.as_bytes(), 1000, payload).unwrap());
    let options = VerifyWebhookOptions { tolerance_seconds: Some(300), now_unix_seconds: Some(1100) };
    let header = format!("t=1000,v1={signature}");
    let verified = verify_webhook_signature(secret, Some(&header), payload, options).unwrap();
    assert_eq!(verified.timestamp, 1000);
    let multi = format!("t=1000,v1={},v1={signature}", "0".repeat(64));
    assert_eq!(verify_webhook_signature(secret, Some(&multi), payload, options).unwrap().signature_index, 1);
    let expired = VerifyWebhookOptions { tolerance_seconds: Some(10), now_unix_seconds: Some(5000) };
    assert_eq!(verify_webhook_signature(secret, Some(&header), payload, expired).unwrap_err().code, "signature_expired");
    assert_eq!(verify_webhook_signature(secret, Some("v1=zz"), payload, options).unwrap_err().code, "signature_malformed");
    assert_eq!(verify_webhook_signature(secret, None, payload, options).unwrap_err().code, "signature_missing");
    assert_eq!(verify_webhook_signature("", Some(&header), payload, options).unwrap_err().code, "missing_secret");
    let tampered = verify_webhook_signature(secret, Some(&header), b"{}", options).unwrap_err();
    assert_eq!(tampered.code, "signature_mismatch");
    assert!(parse_webhook_signature("t=12345678901234567,v1=ab").is_none());
}

#[test]
fn ulid_is_monotonic_within_a_millisecond() {
    let first = ulid_at(1_700_000_000_000);
    let second = ulid_at(1_700_000_000_000);
    assert_eq!(first.len(), 26);
    assert!(second > first);
    assert_eq!(&first[..10], &second[..10]);
    assert_eq!(ulid().len(), 26);
}

#[test]
fn iso_formatting() {
    assert_eq!(format_iso_millis(0), "1970-01-01T00:00:00.000Z");
    assert_eq!(format_iso_millis(951_782_400_123), "2000-02-29T00:00:00.123Z");
    assert_eq!(format_iso_millis(1_767_225_599_999), "2025-12-31T23:59:59.999Z");
}

fn reference_bookmark(raw: &str) -> Option<(String, u64, u64)> {
    let text = raw.trim();
    let hlc_sep = text.rfind(':').filter(|&i| i > 0)?;
    let seq_sep = text[..hlc_sep].rfind(':').filter(|&i| i > 0)?;
    let origin = &text[..seq_sep];
    let number = |s: &str| (!s.is_empty() && s.bytes().all(|b| b.is_ascii_digit())).then(|| s.parse::<u64>().ok()).flatten();
    if origin.trim().is_empty() {
        return None;
    }
    Some((origin.to_owned(), number(&text[seq_sep + 1..hlc_sep])?, number(&text[hlc_sep + 1..])?))
}

#[test]
fn bookmark_fast_parser_matches_reference() {
    let cases = [
        "n:1:2",
        " node-a:12:34 ",
        "\u{3000}n:1:2\u{a0}",
        "a:b:c:5:18446744073709551615",
        "a:5:18446744073709551616",
        "a:5:000000000000000000000000001",
        "a:5:000000000000000000000000009999999999999999999",
        "a:5:1234567812345678",
        "a:5:12345678x2345678",
        "a:5:123456781234567/",
        "a:5:12345678123456789",
        "a:5:1765000000000000255",
        "  :5:1",
        "a::1",
        "a:1:",
        ":::",
        "a:1:2:",
        "longer-origin-name-with:colons:inside:00:9",
        "a:+1:2",
        "a:1:-2",
        "abc:12345678901234567:9",
        "x:99999999999999999999:1",
        "x:0000000000000000000000042:1",
        "\u{e9}1:2:3",
        "1234567:89:1234567890123456789",
        "",
    ];
    for case in cases {
        let fast = crate::bookmark::BookmarkRef::parse(case).map(|b| (b.origin_node.to_owned(), b.seq, b.hlc));
        assert_eq!(fast, reference_bookmark(case), "{case:?}");
    }
    let base = "node-12345:987654:1765000000000000255";
    for cut in 0..=base.len() {
        for byte in *b"09:a/ " {
            let mut bytes = base.as_bytes().to_vec();
            if cut < bytes.len() {
                bytes[cut] = byte;
            }
            let text = String::from_utf8(bytes).unwrap();
            let fast = crate::bookmark::BookmarkRef::parse(&text).map(|b| (b.origin_node.to_owned(), b.seq, b.hlc));
            assert_eq!(fast, reference_bookmark(&text), "{text:?}");
        }
    }
}

#[test]
fn debug_redacts_bearer_token() {
    let secret = "ts_sess_SUPERSECRET_TOKEN_987654";
    let client = crate::TerraScaleClient::new(crate::ClientOptions::new("http://127.0.0.1:8080").token(secret)).unwrap();
    let db = client.db("main");
    let files = client.files(None);
    let auth = client.auth();
    for formatted in [format!("{client:?}"), format!("{db:?}"), format!("{files:?}"), format!("{auth:?}")] {
        assert!(!formatted.contains(secret), "token leaked in Debug: {formatted}");
    }
}

#[test]
fn parse_http_date_rejects_overflow_inputs() {
    let bad = [
        "Sun, 06 Nov 999999999999 08:49:37 GMT",
        "Sun, 06 Jan 1970 -9223372036854775808:0:0 GMT",
        "Sun, 06 Jan -9223372036854775808 08:49:37 GMT",
        "Sun, 06 Jan 9223372036854775807 08:49:37 GMT",
        "Sun, 06 Jan 1969 08:49:37 GMT",
    ];
    for input in bad {
        assert_eq!(crate::http_error::parse_http_date(input), None, "{input}");
    }
    assert!(crate::http_error::parse_http_date("Sun, 06 Nov 2026 08:49:37 GMT").is_some());
}
