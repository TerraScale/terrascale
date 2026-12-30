use serde_json::{json, Value};
use std::sync::{Arc, Mutex};

use crate::client::{ClientOptions, TerraScaleClient};
use crate::collection::SearchOptions;
use crate::enums::TransactionOpKind;
use crate::error::VALIDATION_ERROR;
use crate::handler::{HandlerFuture, HeaderMap, HttpRequest, HttpResponse, StatusCode};
use crate::models::{SearchLanguage, SearchMatch, SearchVector, TransactionOperation, TransactionRequest};
use crate::transaction::{TransactionBuilder, TransactionWriteOptions};

const VERSION: &str = "2026-12-30T11:00:00.1234567Z";

type Sent = Arc<Mutex<Vec<(String, String)>>>;

fn client(status: StatusCode, reply: &'static str) -> (TerraScaleClient, Sent) {
    let sent = Sent::default();
    let seen = sent.clone();
    let handler = move |request: HttpRequest| -> HandlerFuture {
        let body = String::from_utf8(request.body.to_vec()).unwrap();
        seen.lock().unwrap().push((request.url.replace("http://tx.invalid", ""), body));
        Box::pin(async move { Ok(HttpResponse::from_bytes(status, HeaderMap::new(), reply)) })
    };
    (TerraScaleClient::new(ClientOptions::new("http://tx.invalid").handler(handler)).unwrap(), sent)
}

fn guard() -> TransactionWriteOptions {
    TransactionWriteOptions::new().if_updated_at(VERSION)
}

#[tokio::test]
async fn check_and_the_options_have_the_exact_wire_body_and_the_answer_keeps_every_digit() {
    let reply = r#"{"results":[{"op":"Check","collection":"rules","id":"tax","document":null},{"op":"Update","collection":"a","id":"1","updatedAt":"2026-12-30T11:00:00.7654321Z"},{"op":"Delete","collection":"a","id":"3","missing":true}]}"#;
    let (client, sent) = client(StatusCode::OK, reply);
    let answer = client
        .db("main")
        .begin_transaction()
        .check("rules", "tax", VERSION)
        .update_with("a", "1", &json!({"n": 1}), &["old".to_owned()], &guard())
        .upsert_with("a", "2", &json!({"q": "\"$unset"}), &guard())
        .delete_with("a", "3", &guard().if_exists())
        .delete("a", "4")
        .return_documents(false)
        .commit(None)
        .await
        .unwrap();
    let expected = format!(
        concat!(
            r#"{{"operations":[{{"op":"Check","collection":"rules","id":"tax","ifUpdatedAt":"{v}"}},"#,
            r#"{{"op":"Update","collection":"a","id":"1","ifUpdatedAt":"{v}","data":{{"$unset":["old"],"n":1}}}},"#,
            r#"{{"op":"Upsert","collection":"a","id":"2","ifUpdatedAt":"{v}","data":{{"q":"\"$unset"}}}},"#,
            r#"{{"op":"Delete","collection":"a","id":"3","ifUpdatedAt":"{v}","ifExists":true}},"#,
            r#"{{"op":"Delete","collection":"a","id":"4"}}],"returnDocuments":false}}"#
        ),
        v = VERSION
    );
    assert_eq!(*sent.lock().unwrap(), vec![(String::from("/databases/main/transactions"), expected)]);
    let [check, update, delete] = answer.results.as_slice() else { panic!("three results") };
    assert_eq!((check.op, check.document.is_none(), check.updated_at.is_none(), check.missing), (TransactionOpKind::Check, true, true, false));
    assert_eq!(update.updated_at.as_deref(), Some("2026-12-30T11:00:00.7654321Z"));
    assert!(delete.missing);
}

#[tokio::test]
async fn bad_guards_are_refused_before_anything_is_sent() {
    let (client, sent) = client(StatusCode::OK, r#"{"results":[]}"#);
    let begin = || client.db("main").begin_transaction();
    let blank = TransactionWriteOptions::new().if_updated_at(" ");
    let if_exists = TransactionWriteOptions::new().if_exists();
    for builder in [
        begin().check("rules", "", VERSION),
        begin().check("rules", "tax", ""),
        begin().update_with("a", "1", &json!({}), &[], &blank),
        begin().delete_with("a", "1", &blank),
        begin().upsert_with("a", "1", &json!({}), &if_exists),
    ] {
        assert!(builder.is_empty());
        assert_eq!(builder.commit(None).await.unwrap_err().code, VALIDATION_ERROR);
    }
    let guarded = begin().delete("a", "1").delete_with("a", "2", &guard());
    assert_eq!(guarded.operations()[1].op, TransactionOpKind::Delete);
    assert_eq!(guarded.try_to_request().unwrap_err().code, VALIDATION_ERROR);
    assert_eq!(client.db("main").run_transaction(&guarded.to_request(), None).await.unwrap_err().code, VALIDATION_ERROR);
    assert!(sent.lock().unwrap().is_empty());
}

#[test]
fn a_builder_without_guards_still_gives_the_same_request() {
    let data = json!({"big": u64::MAX, "low": i64::MIN, "exact": 0.1 + 0.2, "tiny": 5e-324, "text": "\u{1}\"\\é", "list": [null, true, {"a": []}]});
    let builder = TransactionBuilder::detached().create("a", &data, None).create("a", &[1], None).upsert("b\"", "1", &data);
    assert_eq!(builder.validation_error().unwrap().code, "invalid_document");
    let builder = TransactionBuilder::detached().create("a", &data, None).upsert("b\"", "1", &data);
    let operation = |op, collection: &str, id: Option<&str>| TransactionOperation {
        op,
        collection: collection.to_owned(),
        id: id.map(str::to_owned),
        data: Some(data.clone()),
    };
    let request = TransactionRequest {
        operations: vec![operation(TransactionOpKind::Create, "a", None), operation(TransactionOpKind::Upsert, "b\"", Some("1"))],
    };
    assert_eq!((builder.len(), builder.to_request()), (2, request.clone()));
    assert_eq!(builder.encode_body().unwrap(), serde_json::to_vec(&request).unwrap());
    let builder = builder.ack("jobs", "m", "l");
    assert_eq!(builder.operations()[2].data, Some(json!({"lease": "l"})));
    assert_eq!(TransactionBuilder::detached().encode_body().unwrap(), br#"{"operations":[]}"#);
}

#[tokio::test]
async fn a_refused_transaction_names_the_operation() {
    let reply = r#"{"code":"precondition_failed","message":"changed","operation":{"index":3,"collection":"rules","id":"tax"}}"#;
    let (client, _) = client(StatusCode::PRECONDITION_FAILED, reply);
    let error = client.db("main").begin_transaction().check("rules", "tax", VERSION).commit(None).await.unwrap_err();
    let operation = error.operation().unwrap();
    assert_eq!((error.status, operation.index), (Some(412), 3));
    assert_eq!((operation.collection.as_deref(), operation.id.as_deref()), (Some("rules"), Some("tax")));
}

#[tokio::test]
async fn search_options_use_the_canonical_get_and_a_vector_uses_post() {
    let (client, sent) = client(StatusCode::OK, r#"{"items":[{"id":"a","score":1.5}],"total":1,"limit":1000,"offset":0}"#);
    let notes = client.db("main").collection::<Value>("notes");
    let mut options = SearchOptions {
        limit: Some(1000),
        matching: Some(SearchMatch::Any),
        languages: vec![SearchLanguage::Portuguese, SearchLanguage::English],
        scores: true,
        ..SearchOptions::default()
    };
    assert_eq!(notes.search_ids("a b", Some(&options)).await.unwrap().items[0].score, 1.5);
    options.vector = Some(SearchVector { field: "v".into(), vector: vec![0.5] });
    notes.search_ids("a", Some(&options)).await.unwrap();
    options.select = vec!["t".into()];
    assert_eq!(notes.search_ids("a", Some(&options)).await.unwrap_err().code, VALIDATION_ERROR);
    let sent = sent.lock().unwrap();
    let path = "/databases/main/collections/notes/search";
    assert_eq!(sent[0], (format!("{path}?idsOnly=true&languages=pt%2Cen&limit=1000&match=any&q=a+b&scores=true"), String::new()));
    let body = r#"{"query":"a","limit":1000,"match":"any","languages":["pt","en"],"scores":true,"idsOnly":true,"vector":{"field":"v","vector":[0.5]}}"#;
    assert_eq!(sent[1], (path.to_owned(), body.to_owned()));
    assert_eq!(sent.len(), 2);
}
