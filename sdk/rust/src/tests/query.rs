use futures_util::StreamExt;
use serde_json::{json, Value};
use std::sync::{Arc, Mutex};

use crate::enums::SortDirection;
use crate::error::{ErrorKind, SdkError};
use crate::filter::Filter;
use crate::models::{Page, QueryResponse};
use crate::pagination::stream_cursor_pages;
use crate::query::QueryBuilder;

#[test]
fn where_shortcuts_combine_into_flat_and_groups() {
    let builder = QueryBuilder::<Value>::detached().where_eq("a", 1).where_gt("b", 2).where_is_null("c");
    let encoded = serde_json::to_value(builder.request()).unwrap();
    assert_eq!(encoded["where"]["op"], "And");
    assert_eq!(encoded["where"]["children"].as_array().unwrap().len(), 3);
    assert_eq!(encoded["where"]["children"][0], json!({"op": "Eq", "field": "a", "value": 1}));
    assert!(encoded["where"]["children"][2].get("value").is_none());
}

#[test]
fn filter_helpers_serialize_wire_shape() {
    let node = Filter::or([Filter::in_list("tag", ["x", "y"]), Filter::not(Filter::is_not_null("z"))]);
    let encoded = serde_json::to_value(&node).unwrap();
    assert_eq!(encoded["op"], "Or");
    assert_eq!(encoded["children"][0]["value"], json!(["x", "y"]));
    assert_eq!(encoded["children"][1]["op"], "Not");
    let relation = serde_json::to_value(Filter::relation("author", Some(Filter::eq("name", "a")))).unwrap();
    assert_eq!(relation["relationName"], "author");
    assert_eq!(relation["relationFilter"]["field"], "name");
}

#[test]
fn first_sets_limit_one_and_disables_total() {
    let builder = QueryBuilder::<Value>::detached().limit(50).include_total(true).sort("n", SortDirection::Desc);
    let first = builder.first_builder();
    assert_eq!(first.request().limit, Some(1));
    assert_eq!(first.request().include_total, Some(false));
    assert_eq!(builder.request().limit, Some(50));
    let encoded = serde_json::to_value(first.request()).unwrap();
    assert_eq!(encoded["includeTotal"], false);
    assert_eq!(encoded["sort"][0]["direction"], "Desc");
}

#[test]
fn later_pages_clear_offset_and_set_cursor() {
    let builder = QueryBuilder::<Value>::detached().offset(20).limit(10);
    let first = builder.page_builder(true, None);
    assert_eq!(first.request().offset, Some(20));
    let next = builder.page_builder(false, Some("c2".into()));
    assert_eq!(next.request().offset, None);
    assert_eq!(next.request().cursor.as_deref(), Some("c2"));
    assert_eq!(next.request().limit, Some(10));
}

fn page(items: &[i64], cursor: Option<&str>) -> Page<i64> {
    Page { items: items.to_vec(), next_cursor: cursor.map(str::to_owned) }
}

#[tokio::test]
async fn cursor_stream_follows_cursors_and_fails_on_cycle() {
    let seen = Arc::new(Mutex::new(Vec::new()));
    let log = seen.clone();
    let pages = stream_cursor_pages(
        move |cursor: Option<String>| {
            log.lock().unwrap().push(cursor.clone());
            let result = match cursor.as_deref() {
                None => Ok(page(&[1], Some("a"))),
                Some("a") => Ok(page(&[2], Some("b"))),
                Some("b") => Ok(page(&[3], Some("a"))),
                _ => Err(SdkError::validation_error("unexpected")),
            };
            async move { result }
        },
        None,
    );
    let collected: Vec<_> = pages.collect().await;
    assert_eq!(collected.len(), 4);
    assert!(collected[..3].iter().all(Result::is_ok));
    let error = collected[3].as_ref().unwrap_err();
    assert_eq!((error.code.as_str(), error.kind), ("invalid_cursor", ErrorKind::Parse));
    assert!(error.message.contains("\"a\""));
    assert_eq!(*seen.lock().unwrap(), vec![None, Some("a".into()), Some("b".into())]);
}

#[tokio::test]
async fn cursor_stream_stops_after_error_and_on_initial_cursor_repeat() {
    let errors = stream_cursor_pages(|_: Option<String>| async { Err::<Page<i64>, _>(SdkError::network("x")) }, None);
    assert_eq!(errors.collect::<Vec<_>>().await.len(), 1);
    let repeat = stream_cursor_pages(|_: Option<String>| async { Ok(page(&[1], Some("start"))) }, Some("start".into()));
    let repeat = repeat.collect::<Vec<_>>().await;
    assert_eq!(repeat.len(), 2);
    assert_eq!(repeat[1].as_ref().unwrap_err().code, "invalid_cursor");
    let empty = stream_cursor_pages(|_: Option<String>| async { Ok(page(&[1], Some(""))) }, None);
    assert_eq!(empty.collect::<Vec<_>>().await.len(), 1);
}

#[test]
fn query_response_cursor_page() {
    let response: QueryResponse<Value> = serde_json::from_value(json!({"items": [], "total": 0, "nextCursor": "n"})).unwrap();
    assert_eq!(response.next_cursor.as_deref(), Some("n"));
}


#[test]
fn group_filters_and_aggregate_options_serialize_wire_shape() {
    let filter = Filter::in_groups(["location", "variant"], [vec![json!("north"), json!("red")], vec![json!("south"), json!("blue")]]);
    assert_eq!(serde_json::to_value(&filter).unwrap(), json!({"op": "In", "fields": ["location", "variant"], "value": [["north", "red"], ["south", "blue"]]}));
    let request = crate::models::AggregateRequest { filter: Some(filter), group_by: Some(vec!["location".into()]), metrics: None };
    let plain = crate::models::AggregateOptions::new();
    let body = crate::models::AggregateBody { request: &request, options: &plain };
    assert!(serde_json::to_value(&body).unwrap().get("explain").is_none());
    let asked = crate::models::AggregateOptions::new().explain().numbers(crate::models::AggregateNumbers::Text);
    let body = crate::models::AggregateBody { request: &request, options: &asked };
    let encoded = serde_json::to_value(&body).unwrap();
    assert_eq!(encoded["explain"], true);
    assert_eq!(encoded["numbers"], "Text");
    assert_eq!(encoded["groupBy"], json!(["location"]));
    let answer: crate::models::AggregateAnswer = serde_json::from_value(json!({"rows": [{"quantity": "9007199254740995"}], "plan": {"access": "indexSearch", "index": "by_group", "covering": true, "sorted": true, "warning": null, "summary": "This aggregate reads only the index, which holds every field it uses."}})).unwrap();
    assert_eq!(answer.rows[0]["quantity"], "9007199254740995");
    assert!(answer.plan.unwrap().covering);
}

#[test]
fn aggregate_options_refuse_an_answer_that_ignored_them() {
    let asked = crate::models::AggregateOptions::new().explain().numbers(crate::models::AggregateNumbers::Text);
    let ignored: crate::models::AggregateAnswer = serde_json::from_value(json!({"rows": [{"quantity": 9007199254740995_u64}]})).unwrap();
    assert_eq!(asked.check(ignored).unwrap_err().code, "aggregate_option_ignored");
    let honoured: crate::models::AggregateAnswer = serde_json::from_value(json!({"rows": [], "numbers": "Text", "plan": {"access": "scan"}})).unwrap();
    assert!(asked.check(honoured).is_ok());
}

#[test]
fn aggregate_answer_reads_an_unknown_numbers_value_as_none() {
    let later: crate::models::AggregateAnswer = serde_json::from_value(json!({"rows": [{"n": 1}], "numbers": "Decimal", "plan": null})).unwrap();
    assert_eq!(later.numbers, None);
    assert_eq!(later.rows.len(), 1);
    let asked = crate::models::AggregateOptions::new().numbers(crate::models::AggregateNumbers::Text);
    assert_eq!(asked.check(later).unwrap_err().code, "aggregate_option_ignored");
    let plain = crate::models::AggregateOptions::new();
    let null: crate::models::AggregateAnswer = serde_json::from_value(json!({"rows": [], "numbers": null})).unwrap();
    assert!(plain.check(null).is_ok());
}
