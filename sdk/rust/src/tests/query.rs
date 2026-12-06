use futures_util::StreamExt;
use serde_json::{json, Value};
use std::sync::{Arc, Mutex};

use crate::enums::SortDirection;
use crate::error::SdkError;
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
async fn cursor_stream_follows_cursors_and_stops_on_cycle() {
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
    assert_eq!(collected.len(), 3);
    assert_eq!(*seen.lock().unwrap(), vec![None, Some("a".into()), Some("b".into())]);
}

#[tokio::test]
async fn cursor_stream_stops_after_error_and_on_initial_cursor_repeat() {
    let errors = stream_cursor_pages(|_: Option<String>| async { Err::<Page<i64>, _>(SdkError::network("x")) }, None);
    assert_eq!(errors.collect::<Vec<_>>().await.len(), 1);
    let repeat = stream_cursor_pages(|_: Option<String>| async { Ok(page(&[1], Some("start"))) }, Some("start".into()));
    assert_eq!(repeat.collect::<Vec<_>>().await.len(), 1);
    let empty = stream_cursor_pages(|_: Option<String>| async { Ok(page(&[1], Some(""))) }, None);
    assert_eq!(empty.collect::<Vec<_>>().await.len(), 1);
}

#[test]
fn query_response_cursor_page() {
    let response: QueryResponse<Value> = serde_json::from_value(json!({"items": [], "total": 0, "nextCursor": "n"})).unwrap();
    assert_eq!(response.next_cursor.as_deref(), Some("n"));
}

#[test]
fn direct_query_encoding_matches_serde() {
    use crate::enums::SortDirection;
    use crate::filter::Filter;
    use crate::models::{IncludeSpec, QueryRequest};
    use crate::query::QueryBuilder;
    let requests = [
        QueryRequest::default(),
        QueryBuilder::<Value>::detached()
            .where_eq("category", "cat-1")
            .where_gte("score", -3)
            .where_lt("views", 9.5)
            .where_is_not_null("title")
            .where_in("tags", ["a\"b", "c\\d", "e\u{1}f", "ü"])
            .or(Filter::not(Filter::relation("owner", Some(Filter::exists(String::from("na\nme"), true)))))
            .where_eq("nested", json!({"k": [1, null, u64::MAX]}))
            .sort("score", SortDirection::Desc)
            .sort_by("views")
            .include(IncludeSpec::new("owner"))
            .select(["a", "b\"c"])
            .limit(20)
            .offset(0)
            .cursor(Some("cur\u{7f}sor"))
            .include_total(false)
            .into_request(),
        QueryBuilder::<Value>::detached().where_eq("x", Value::Null).limit(u32::MAX).include_total(true).into_request(),
    ];
    for request in requests {
        assert_eq!(String::from_utf8(request.encode().unwrap()).unwrap(), serde_json::to_string(&request).unwrap());
    }
}
