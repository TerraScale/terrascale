use serde_json::{json, Map, Value};
use std::collections::HashSet;
use tear_pbt::prelude::*;
use terrascale_sdk::live::canonical_key;
use terrascale_sdk::webhook_sig::{compute_webhook_signature, to_hex};
use terrascale_sdk::{
    BookmarkTracker, CausalBookmark, Filter, FilterNode, LiveQueryOptions, QueryBuilder, merge_unset_patch,
    verify_webhook_signature, VerifyWebhookOptions,
};

fn bookmark_text(origin: &str, seq: u64, hlc: u64) -> String {
    format!("{origin}:{seq}:{hlc}")
}

fn pool_name(index: u64) -> &'static str {
    match index % 4 {
        0 => "a",
        1 => "b",
        2 => "c",
        _ => "d",
    }
}

fn names_from(indices: &[u64]) -> Vec<String> {
    indices.iter().map(|index| pool_name(*index).to_owned()).collect()
}

fn letters() -> Gen<String> {
    gen::string_of(gen::char_range('a'..='z'), 1..=6)
}

fn byte_vec(len: std::ops::RangeInclusive<usize>) -> Gen<Vec<u8>> {
    gen::vec(gen::u8_range(0..=255), len)
}

fn leaf(field: &str, value: i64) -> FilterNode {
    Filter::eq(field.to_owned(), json!(value))
}

#[tear_pbt::test]
fn bookmark_format_parse_roundtrip() {
    property(
        (letters(), gen::u64_range(0..=1_000_000), gen::u64_range(0..=1_000_000)),
        |cx, (origin, seq, hlc)| {
            cx.collect(if seq == 0 { "seq-zero" } else { "seq-nonzero" });
            cx.collect(if hlc == 0 { "hlc-zero" } else { "hlc-nonzero" });
            let text = bookmark_text(&origin, seq, hlc);
            let parsed = CausalBookmark::parse(&text);
            prop_assert_eq!(parsed, Some(CausalBookmark { origin_node: origin.clone(), seq, hlc }), "roundtrip {text}");
            let borrowed = terrascale_sdk::BookmarkRef::parse(&text);
            prop_assert!(borrowed.is_some_and(|b| b.origin_node == origin.as_str() && b.seq == seq && b.hlc == hlc), "borrowed {text}");
        },
    )
    .id("bookmark_format_parse_roundtrip")
    .check();
}

#[tear_pbt::test]
fn bookmark_origin_with_colons_roundtrips() {
    let origin = gen::tuple((letters(), letters())).map(|(left, right)| format!("{left}:{right}"));
    property(
        (origin, gen::u64_range(0..=1000), gen::u64_range(0..=1000)),
        |_cx, (origin, seq, hlc)| {
            let text = bookmark_text(&origin, seq, hlc);
            prop_assert_eq!(
                CausalBookmark::parse(&text),
                Some(CausalBookmark { origin_node: origin, seq, hlc }),
                "colon-origin {text}"
            );
        },
    )
    .id("bookmark_origin_with_colons_roundtrips")
    .check();
}

#[tear_pbt::test]
fn bookmark_arbitrary_parse_reformat_stable() {
    property(gen::string().max_len(24), |cx, raw| {
        if let Some(parsed) = CausalBookmark::parse(&raw) {
            cx.collect("parsed");
            prop_assert!(!parsed.origin_node.trim().is_empty(), "blank origin in {raw:?}");
            let text = bookmark_text(&parsed.origin_node, parsed.seq, parsed.hlc);
            prop_assert_eq!(CausalBookmark::parse(&text), Some(parsed), "reformat {raw:?} as {text:?}");
        } else {
            cx.collect("rejected");
        }
    })
    .id("bookmark_arbitrary_parse_reformat_stable")
    .check();
}

#[tear_pbt::test]
fn bookmark_malformed_numbers_rejected() {
    let bad_seq = gen::constant_from([
        String::new(),
        "x".to_owned(),
        "12a".to_owned(),
        "-1".to_owned(),
        " 1".to_owned(),
        "1 ".to_owned(),
        "99999999999999999999999".to_owned(),
        "+1".to_owned(),
    ]);
    let bad_hlc = gen::constant_from([
        String::new(),
        "x".to_owned(),
        "12a".to_owned(),
        "-1".to_owned(),
        " 1".to_owned(),
        "99999999999999999999999".to_owned(),
        "+1".to_owned(),
    ]);
    property(
        (letters(), bad_seq, bad_hlc, gen::u64_range(0..=1000), gen::u64_range(0..=1000)),
        |_cx, (origin, bad_seq, bad_hlc, seq, hlc)| {
            let bad_seq_text = format!("{origin}:{bad_seq}:{hlc}");
            prop_assert!(CausalBookmark::parse(&bad_seq_text).is_none(), "bad seq accepted {bad_seq_text:?}");
            let bad_hlc_text = format!("{origin}:{seq}:{bad_hlc}");
            prop_assert!(CausalBookmark::parse(&bad_hlc_text).is_none(), "bad hlc accepted {bad_hlc_text:?}");
            prop_assert!(CausalBookmark::parse(&origin).is_none(), "colonless accepted {origin:?}");
            prop_assert!(CausalBookmark::parse(":1:2").is_none(), "empty origin accepted");
            prop_assert!(CausalBookmark::parse("n1:2").is_none(), "one-number accepted");
        },
    )
    .id("bookmark_malformed_numbers_rejected")
    .check();
}

#[tear_pbt::test]
fn bookmark_newer_ordering() {
    property(
        (
            gen::u64_range(0..=3),
            gen::u64_range(0..=3),
            gen::u64_range(0..=3),
            gen::u64_range(0..=3),
        ),
        |cx, (seq_a, hlc_a, seq_b, hlc_b)| {
            let a = CausalBookmark { origin_node: "n".to_owned(), seq: seq_a, hlc: hlc_a };
            let b = CausalBookmark { origin_node: "m".to_owned(), seq: seq_b, hlc: hlc_b };
            let expected = hlc_a > hlc_b || (hlc_a == hlc_b && seq_a > seq_b);
            cx.collect(if expected { "a-newer" } else { "a-not-newer" });
            prop_assert_eq!(a.is_newer_than(Some(&b)), expected, "ordering a={a:?} b={b:?}");
            prop_assert!(!(a.is_newer_than(Some(&b)) && b.is_newer_than(Some(&a))), "both newer a={a:?} b={b:?}");
            prop_assert!(!a.is_newer_than(Some(&a)), "self newer {a:?}");
            prop_assert!(a.is_newer_than(None), "none ordering {a:?}");
        },
    )
    .id("bookmark_newer_ordering")
    .check();
}

#[tear_pbt::test]
fn bookmark_tracker_monotonic() {
    property(
        (
            gen::u64_range(0..=3),
            gen::u64_range(0..=3),
            gen::u64_range(0..=3),
            gen::u64_range(0..=3),
        ),
        |_cx, (seq_a, hlc_a, seq_b, hlc_b)| {
            let a = CausalBookmark { origin_node: "n".to_owned(), seq: seq_a, hlc: hlc_a };
            let b = CausalBookmark { origin_node: "n".to_owned(), seq: seq_b, hlc: hlc_b };
            let text_a = bookmark_text("n", seq_a, hlc_a);
            let text_b = bookmark_text("n", seq_b, hlc_b);
            let b_newer = b.is_newer_than(Some(&a));
            let tracker = BookmarkTracker::new(None);
            prop_assert!(tracker.observe(&text_a), "first observe rejected {text_a}");
            prop_assert_eq!(tracker.parsed(), Some(a.clone()), "tracker after a");
            prop_assert_eq!(tracker.observe(&text_b), b_newer, "observe b={text_b} after a={text_a}");
            prop_assert_eq!(tracker.parsed(), Some(if b_newer { b.clone() } else { a.clone() }), "tracker after b");
            prop_assert!(!tracker.observe(&text_a), "re-observe a accepted");
        },
    )
    .id("bookmark_tracker_monotonic")
    .check();
}

#[tear_pbt::test]
fn filter_leaf_json_roundtrip() {
    property(
        (letters(), gen::i64_range(-9..=9), gen::u64_range(0..=6), gen::bool()),
        |cx, (field, value, op, flag)| {
            let node = match op {
                0 => Filter::eq(field.clone(), json!(value)),
                1 => Filter::neq(field.clone(), json!(value)),
                2 => Filter::gt(field.clone(), json!(value.to_string())),
                3 => Filter::in_list(field.clone(), [value, value + 1]),
                4 => Filter::is_null(field.clone()),
                5 => Filter::exists(field.clone(), flag),
                _ => Filter::contains(field.clone(), format!("v{value}")),
            };
            cx.collect(match op {
                0 => "eq",
                1 => "neq",
                2 => "gt",
                3 => "in",
                4 => "is-null",
                5 => "exists",
                _ => "contains",
            });
            let text = serde_json::to_string(&node);
            prop_assert!(text.is_ok(), "leaf serialize failed");
            if let Ok(text) = text {
                let back: Result<FilterNode, _> = serde_json::from_str(&text);
                prop_assert_eq!(back.ok(), Some(node.clone()), "leaf roundtrip {text}");
            }
            let value_form = serde_json::to_value(&node).ok().and_then(|v| serde_json::to_string(&v).ok());
            let again = value_form.as_ref().and_then(|text| serde_json::to_string(&serde_json::from_str::<Value>(text).ok()?).ok());
            prop_assert_eq!(again, value_form, "canonical value stability");
        },
    )
    .id("filter_leaf_json_roundtrip")
    .check();
}

#[tear_pbt::test]
fn filter_and_or_flatten_order() {
    let spec = gen::tuple((letters(), gen::i64_range(-5..=5)));
    property(
        (gen::vec(spec, 1..=5), gen::bool()),
        |cx, (specs, use_or)| {
            let leaves: Vec<FilterNode> = specs.iter().map(|(field, value)| leaf(field, *value)).collect();
            let mut folded = leaves.first().cloned();
            for next in leaves.iter().skip(1) {
                folded = folded.map(|node| if use_or { node.or(next.clone()) } else { node.and(next.clone()) });
            }
            let node = folded;
            prop_assert!(node.is_some(), "empty fold");
            if let Some(node) = node {
                cx.collect(if use_or { "or" } else { "and" });
                if leaves.len() == 1 {
                    prop_assert_eq!(node, leaves[0].clone(), "single fold stays leaf");
                } else {
                    let expected_op = if use_or { terrascale_sdk::FilterOp::Or } else { terrascale_sdk::FilterOp::And };
                    prop_assert_eq!(node.op, expected_op, "fold op");
                    prop_assert_eq!(node.children, Some(leaves.clone()), "fold children order");
                }
                let text = serde_json::to_string(&node).ok();
                let back = text.as_ref().and_then(|text| serde_json::from_str::<FilterNode>(text).ok());
                prop_assert_eq!(back, Some(node), "fold roundtrip");
            }
        },
    )
    .id("filter_and_or_flatten_order")
    .check();
}

#[tear_pbt::test]
fn filter_not_relation_roundtrip() {
    property(
        (letters(), gen::i64_range(-5..=5), gen::bool()),
        |_cx, (field, value, wrap)| {
            let inner = leaf(&field, value);
            let node = if wrap {
                Filter::relation("rel".to_owned(), Some(inner))
            } else {
                Filter::not(inner)
            };
            let text = serde_json::to_string(&node).ok();
            let back = text.as_ref().and_then(|text| serde_json::from_str::<FilterNode>(text).ok());
            prop_assert_eq!(back, Some(node.clone()), "wrap roundtrip");
            prop_assert_eq!(serde_json::to_string(&node).ok(), text, "wrap stability");
        },
    )
    .id("filter_not_relation_roundtrip")
    .check();
}

#[tear_pbt::test]
fn canonical_key_determinism_and_name_insensitive() {
    property(
        (gen::u32_range(0..=20), gen::bool(), gen::u64_range(0..=2)),
        |cx, (limit, flagged, name_kind)| {
            let filter = if flagged { Some(Filter::eq("done", json!(false))) } else { None };
            let named = LiveQueryOptions {
                name: Some(format!("name-{name_kind}")),
                filter: filter.clone(),
                limit: Some(limit),
                ..LiveQueryOptions::default()
            };
            let plain = LiveQueryOptions { filter: filter.clone(), limit: Some(limit), ..LiveQueryOptions::default() };
            let key_named = canonical_key("query", "todos", Some(&named));
            let key_plain = canonical_key("query", "todos", Some(&plain));
            let key_again = canonical_key("query", "todos", Some(&plain));
            cx.collect(if flagged { "filtered" } else { "unfiltered" });
            prop_assert_eq!(key_named, key_plain, "name changed key");
            prop_assert_eq!(key_again, key_plain, "key not deterministic");
            let other = LiveQueryOptions { filter, limit: Some(limit + 1), ..LiveQueryOptions::default() };
            prop_assert_ne!(canonical_key("query", "todos", Some(&other)), key_plain, "limit change kept key");
            prop_assert_ne!(canonical_key("query", "other", Some(&plain)), key_plain, "collection change kept key");
            prop_assert_ne!(canonical_key("doc", "todos", Some(&plain)), key_plain, "kind change kept key");
        },
    )
    .id("canonical_key_determinism_and_name_insensitive")
    .check();
}

#[tear_pbt::test]
fn query_request_canonical_stability() {
    property(
        (
            gen::u32_range(0..=100),
            gen::i64_range(-9..=9),
            gen::bool(),
            gen::bool(),
            gen::vec(gen::u64_range(0..=3), 0..=3),
        ),
        |_cx, (limit, value, desc, total, select_idx)| {
            let builder = QueryBuilder::<Value>::detached()
                .where_eq("n", json!(value))
                .limit(limit)
                .sort_by(if desc { "-n" } else { "n" })
                .select(names_from(&select_idx))
                .include_total(total);
            let request = builder.request().clone();
            let first = request.encode().ok();
            let second = request.encode().ok();
            prop_assert!(first.is_some(), "request encode failed");
            prop_assert_eq!(first, second, "request encode unstable");
            let back = first.as_ref().and_then(|bytes| serde_json::from_slice(bytes).ok());
            prop_assert_eq!(back, Some(request.clone()), "request roundtrip");
            let via_value = serde_json::to_value(&request).ok().and_then(|v| serde_json::to_string(&v).ok());
            let via_value_again = via_value.as_ref().and_then(|text| serde_json::from_str::<Value>(text).ok()).and_then(|v| serde_json::to_string(&v).ok());
            prop_assert_eq!(via_value_again, via_value, "request canonical value unstable");
        },
    )
    .id("query_request_canonical_stability")
    .check();
}

#[tear_pbt::test]
fn unset_merge_dedup_order_and_preservation() {
    property(
        (
            gen::vec(gen::u64_range(0..=3), 0..=5),
            gen::vec(gen::u64_range(0..=3), 0..=5),
            gen::bool(),
            gen::i64_range(-100..=100),
        ),
        |cx, (existing_idx, extra_idx, has_existing, other)| {
            let existing = names_from(&existing_idx);
            let extra = names_from(&extra_idx);
            let mut patch = Map::new();
            patch.insert("x".to_owned(), json!(other));
            patch.insert("nested".to_owned(), json!({"keep": true}));
            if has_existing {
                patch.insert("$unset".to_owned(), json!(existing));
            }
            let result = merge_unset_patch(patch.clone(), &extra);
            prop_assert!(result.is_ok(), "valid unset merge failed: {result:?}");
            if let Ok(result) = result {
                cx.collect(if has_existing { "has-existing" } else { "no-existing" });
                prop_assert_eq!(result.get("x"), Some(&json!(other)), "other key changed");
                prop_assert_eq!(result.get("nested"), Some(&json!({"keep": true})), "nested key changed");
                if !has_existing && extra.is_empty() {
                    prop_assert_eq!(result, patch, "empty merge changed patch");
                    prop_assert!(!result.contains_key("$unset"), "empty merge added unset");
                } else {
                    let mut seen: HashSet<String> = HashSet::new();
                    let mut expected: Vec<String> = Vec::new();
                    let existing_names: &[String] = if has_existing { &existing } else { &[] };
                    for name in existing_names.iter().chain(extra.iter()) {
                        if seen.insert(name.clone()) {
                            expected.push(name.clone());
                        }
                    }
                    prop_assert_eq!(result.get("$unset"), Some(&json!(expected)), "merged unset value");
                    let again = merge_unset_patch(result.clone(), &extra);
                    prop_assert_eq!(again.ok(), Some(result), "merge not idempotent");
                }
            }
        },
    )
    .id("unset_merge_dedup_order_and_preservation")
    .check();
}

#[tear_pbt::test]
fn unset_rejections() {
    property(
        (
            gen::vec(gen::u64_range(0..=3), 0..=3),
            gen::u64_range(0..=2),
            gen::bool(),
        ),
        |_cx, (valid_idx, bad_kind, in_extra)| {
            let valid = names_from(&valid_idx);
            let bad = match bad_kind {
                0 => "",
                1 => " ",
                _ => "\t",
            };
            if in_extra {
                let mut extra = valid.clone();
                extra.push(bad.to_owned());
                let mut patch = Map::new();
                patch.insert("x".to_owned(), json!(1));
                let result = merge_unset_patch(patch, &extra);
                prop_assert!(result.is_err(), "invalid extra accepted {extra:?}");
                if let Err(error) = result {
                    prop_assert_eq!(error.code.as_str(), "validation_error", "invalid extra code");
                }
            } else {
                let shapes: Vec<Value> = vec![
                    json!("a"),
                    json!(["a", 1]),
                    json!([""]),
                    json!(null),
                    json!([null]),
                ];
                let shape = shapes.get((bad_kind as usize) % shapes.len()).cloned().unwrap_or(Value::Null);
                let mut patch = Map::new();
                patch.insert("x".to_owned(), json!(1));
                patch.insert("$unset".to_owned(), shape);
                let result = merge_unset_patch(patch, &valid);
                prop_assert!(result.is_err(), "invalid existing accepted");
                if let Err(error) = result {
                    prop_assert_eq!(error.code.as_str(), "validation_error", "invalid existing code");
                }
            }
        },
    )
    .id("unset_rejections")
    .check();
}

#[tear_pbt::test]
fn webhook_valid_acceptance_and_window() {
    property(
        (
            gen::string_of(gen::char_range('a'..='z'), 1..=8),
            gen::u64_range(0..=999_999_999_999_999),
            byte_vec(0..=24),
        ),
        |cx, (secret, timestamp, payload)| {
            cx.collect(if payload.is_empty() { "empty-payload" } else { "payload" });
            let signature = compute_webhook_signature(secret.as_bytes(), timestamp, &payload);
            prop_assert!(signature.is_ok(), "signature compute failed");
            if let Ok(signature) = signature {
                let header = format!("t={timestamp},v1={}", to_hex(&signature));
                let options = VerifyWebhookOptions { tolerance_seconds: None, now_unix_seconds: Some(timestamp) };
                let verified = verify_webhook_signature(&secret, Some(&header), &payload, options);
                prop_assert!(
                    verified.is_ok_and(|v| v.timestamp == timestamp && v.signature_index == 0),
                    "valid signature rejected {header}"
                );
                let boundary = VerifyWebhookOptions { tolerance_seconds: Some(300), now_unix_seconds: Some(timestamp + 300) };
                prop_assert!(verify_webhook_signature(&secret, Some(&header), &payload, boundary).is_ok(), "boundary rejected");
                let expired = VerifyWebhookOptions { tolerance_seconds: Some(300), now_unix_seconds: Some(timestamp + 301) };
                let late = verify_webhook_signature(&secret, Some(&header), &payload, expired);
                prop_assert!(late.is_err_and(|e| e.code == "signature_expired"), "expired accepted");
                let future = VerifyWebhookOptions { tolerance_seconds: Some(300), now_unix_seconds: Some(timestamp.saturating_sub(301)) };
                if timestamp > 301 {
                    let early = verify_webhook_signature(&secret, Some(&header), &payload, future);
                    prop_assert!(early.is_err_and(|e| e.code == "signature_expired"), "future-early accepted");
                }
            }
        },
    )
    .id("webhook_valid_acceptance_and_window")
    .check();
}

#[tear_pbt::test]
fn webhook_tamper_rejection() {
    property(
        (
            gen::string_of(gen::char_range('a'..='z'), 1..=8),
            gen::u64_range(0..=999_999_999_999_999),
            byte_vec(1..=16),
            gen::usize_range(0..=15),
            gen::u8_range(0..=255),
            gen::u64_range(0..=63),
        ),
        |_cx, (secret, timestamp, payload, index, delta, hex_pos)| {
            assume!(delta != 0);
            let signature = compute_webhook_signature(secret.as_bytes(), timestamp, &payload);
            prop_assert!(signature.is_ok(), "signature compute failed");
            if let Ok(signature) = signature {
                let hex = to_hex(&signature);
                let header = format!("t={timestamp},v1={hex}");
                let options = VerifyWebhookOptions { tolerance_seconds: None, now_unix_seconds: Some(timestamp) };
                let at = index % payload.len();
                let mut tampered = payload.clone();
                if let Some(byte) = tampered.get_mut(at) {
                    *byte ^= delta;
                }
                let bad_payload = verify_webhook_signature(&secret, Some(&header), &tampered, options);
                prop_assert!(bad_payload.is_err_and(|e| e.code == "signature_mismatch"), "tampered payload accepted");
                let mut chars: Vec<char> = hex.chars().collect();
                let pos = (hex_pos as usize) % chars.len();
                if let Some(slot) = chars.get_mut(pos) {
                    *slot = if *slot == '0' { '1' } else { '0' };
                }
                let tampered_hex: String = chars.iter().collect();
                let tampered_header = format!("t={timestamp},v1={tampered_hex}");
                let bad_sig = verify_webhook_signature(&secret, Some(&tampered_header), &payload, options);
                prop_assert!(bad_sig.is_err_and(|e| e.code == "signature_mismatch"), "tampered signature accepted");
                let wrong_secret = format!("{secret}x");
                let bad_secret = verify_webhook_signature(&wrong_secret, Some(&header), &payload, options);
                prop_assert!(bad_secret.is_err_and(|e| e.code == "signature_mismatch"), "wrong secret accepted");
                let bogus = if hex.starts_with('0') { "1".repeat(64) } else { "0".repeat(64) };
                let multi = format!("t={timestamp},v1={bogus},v1={hex}");
                let verified = verify_webhook_signature(&secret, Some(&multi), &payload, options);
                prop_assert!(verified.is_ok_and(|v| v.signature_index == 1), "second signature not accepted");
            }
        },
    )
    .id("webhook_tamper_rejection")
    .check();
}

#[tear_pbt::test]
fn webhook_malformed_rejection() {
    property(
        (
            gen::string_of(gen::char_range('a'..='z'), 1..=8),
            gen::u64_range(0..=999_999_999_999_999),
            byte_vec(0..=8),
            gen::u64_range(0..=4),
        ),
        |_cx, (secret, timestamp, payload, mode)| {
            let signature = compute_webhook_signature(secret.as_bytes(), timestamp, &payload);
            prop_assert!(signature.is_ok(), "signature compute failed");
            if let Ok(signature) = signature {
                let hex = to_hex(&signature);
                let valid = format!("t={timestamp},v1={hex}");
                let options = VerifyWebhookOptions { tolerance_seconds: None, now_unix_seconds: Some(timestamp) };
                let (header, code): (Option<String>, &str) = match mode {
                    0 => (None, "signature_missing"),
                    1 => (Some(String::new()), "signature_missing"),
                    2 => (Some(timestamp.to_string()), "signature_malformed"),
                    3 => (Some(format!("v1={hex}")), "signature_malformed"),
                    _ => (Some(format!("t={timestamp}")), "signature_malformed"),
                };
                let result = verify_webhook_signature(&secret, header.as_deref(), &payload, options);
                prop_assert!(result.as_ref().is_err_and(|e| e.code == code), "malformed mode {mode} accepted: {result:?}");
                let empty_secret = verify_webhook_signature("", Some(&valid), &payload, options);
                prop_assert!(empty_secret.is_err_and(|e| e.code == "missing_secret"), "empty secret accepted");
            }
        },
    )
    .id("webhook_malformed_rejection")
    .check();
}
