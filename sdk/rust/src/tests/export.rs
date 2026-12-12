use futures_util::StreamExt;
use serde_json::Value;
use std::sync::{Arc, Mutex};

use crate::client::{ClientOptions, TerraScaleClient};
use crate::error::{ErrorCategory, ErrorKind};
use crate::export::{CollectionExportFormat, CollectionExportOptions, COLLECTION_EXPORT_MAX_LIMIT, NDJSON_MEDIA_TYPE};
use crate::filter::Filter;
use crate::handler::{Bytes, HandlerFuture, HeaderMap, HttpRequest, HttpResponse, StatusCode};
use crate::models::SortSpec;

type Seen = Arc<Mutex<Vec<(String, Option<String>)>>>;

fn export_handler(seen: &Seen) -> impl Fn(HttpRequest) -> HandlerFuture + Send + Sync + 'static {
    let seen = Arc::clone(seen);
    move |request: HttpRequest| -> HandlerFuture {
        let url = request.url.clone();
        let accept = request.headers.get("accept").and_then(|v| v.to_str().ok()).map(str::to_owned);
        let seen = Arc::clone(&seen);
        Box::pin(async move {
            seen.lock().unwrap().push((url.clone(), accept));
            let mut headers = HeaderMap::new();
            let body: &[u8] = if url.contains("format=json") {
                headers.insert("content-type", "application/json".parse().unwrap());
                headers.insert("content-disposition", "attachment; filename=\"posts.json\"".parse().unwrap());
                br#"[{"id":"a","createdAt":"c","updatedAt":"u","data":{"title":"One"}},{"id":"b","createdAt":"c","updatedAt":"u","data":{"title":"Two"}}]"#
            } else {
                headers.insert("content-type", "application/x-ndjson".parse().unwrap());
                headers.insert("content-disposition", "attachment; filename=\"posts.ndjson\"".parse().unwrap());
                b"{\"id\":\"a\",\"createdAt\":\"c\",\"updatedAt\":\"u\",\"data\":{\"title\":\"One\"}}\n{\"id\":\"b\",\"createdAt\":\"c\",\"updatedAt\":\"u\",\"data\":{\"title\":\"Two\"}}\n"
            };
            let chunks = body.chunks(24).map(|chunk| Ok(Bytes::copy_from_slice(chunk)));
            Ok(HttpResponse::from_stream(StatusCode::OK, headers, futures_util::stream::iter(chunks)))
        })
    }
}

#[test]
fn export_format_wire_names() {
    assert_eq!(CollectionExportFormat::default(), CollectionExportFormat::Ndjson);
    assert_eq!(CollectionExportFormat::parse(""), Some(CollectionExportFormat::Ndjson));
    assert_eq!(CollectionExportFormat::parse(" NDJSON "), Some(CollectionExportFormat::Ndjson));
    assert_eq!(CollectionExportFormat::parse("Json"), Some(CollectionExportFormat::Json));
    assert_eq!(CollectionExportFormat::parse("xml"), None);
    assert_eq!(CollectionExportFormat::Ndjson.as_str(), "ndjson");
    assert_eq!(CollectionExportFormat::Ndjson.media_type(), NDJSON_MEDIA_TYPE);
    assert_eq!(CollectionExportFormat::Json.as_str(), "json");
    assert_eq!(CollectionExportFormat::Json.media_type(), "application/json");
    assert_eq!(serde_json::to_string(&CollectionExportFormat::Json).unwrap(), "\"json\"");
    assert_eq!(serde_json::from_str::<CollectionExportFormat>("\"ndjson\"").unwrap(), CollectionExportFormat::Ndjson);
}

#[tokio::test]
async fn export_streams_ndjson_and_json_with_query_and_disposition() {
    let seen: Seen = Arc::new(Mutex::new(Vec::new()));
    let client = TerraScaleClient::new(ClientOptions::new("http://fixture.invalid").api_key("k").handler(export_handler(&seen))).unwrap();
    let posts = client.db_for_project("p", "d").collection::<Value>("posts");

    let options = CollectionExportOptions {
        format: CollectionExportFormat::Ndjson,
        filter: Some(Filter::eq("published", true)),
        sort: vec![SortSpec::desc("createdAt")],
        select: vec!["title".into(), "views".into()],
        limit: Some(20_000),
        ..CollectionExportOptions::default()
    };
    let download = posts.export(options).await.unwrap();
    assert_eq!(download.collection, "posts");
    assert_eq!(download.format, CollectionExportFormat::Ndjson);
    assert_eq!(download.status(), 200);
    assert_eq!(download.content_type(), "application/x-ndjson");
    assert_eq!(download.file_name(), Some("posts.ndjson"));
    let text = download.text().await.unwrap();
    let titles: Vec<String> = text
        .lines()
        .filter(|line| !line.is_empty())
        .map(|line| serde_json::from_str::<Value>(line).unwrap()["data"]["title"].as_str().unwrap().to_owned())
        .collect();
    assert_eq!(titles, ["One", "Two"]);

    let options = CollectionExportOptions { format: CollectionExportFormat::Json, limit: Some(COLLECTION_EXPORT_MAX_LIMIT), ..Default::default() };
    let download = posts.export(options).await.unwrap();
    assert_eq!(download.file_name(), Some("posts.json"));
    assert_eq!(download.content_type(), "application/json");
    let mut stream = download.into_stream().unwrap();
    let mut bytes = Vec::new();
    while let Some(chunk) = stream.next().await {
        bytes.extend_from_slice(&chunk.unwrap());
    }
    assert_eq!(serde_json::from_slice::<Vec<Value>>(&bytes).unwrap().len(), 2);

    let seen = seen.lock().unwrap();
    let (first_url, first_accept) = seen.first().unwrap();
    assert_eq!(first_accept.as_deref(), Some("application/x-ndjson"));
    assert_eq!(
        first_url,
        "http://fixture.invalid/projects/p/databases/d/collections/posts/export?format=ndjson&where=%7B%22op%22%3A%22Eq%22%2C%22field%22%3A%22published%22%2C%22value%22%3Atrue%7D&sort=-createdAt&select=title%2Cviews&limit=20000"
    );
    let (second_url, second_accept) = seen.get(1).unwrap();
    assert_eq!(second_accept.as_deref(), Some("application/json"));
    assert_eq!(second_url, "http://fixture.invalid/projects/p/databases/d/collections/posts/export?format=json&limit=50000");
}

#[tokio::test]
async fn export_rejects_limit_out_of_range_before_sending() {
    let seen: Seen = Arc::new(Mutex::new(Vec::new()));
    let client = TerraScaleClient::new(ClientOptions::new("http://fixture.invalid").api_key("k").handler(export_handler(&seen))).unwrap();
    let posts = client.db_for_project("p", "d").collection::<Value>("posts");
    for limit in [0, COLLECTION_EXPORT_MAX_LIMIT + 1, u32::MAX] {
        let options = CollectionExportOptions { limit: Some(limit), ..Default::default() };
        let error = posts.export(options).await.unwrap_err();
        assert_eq!(error.kind, ErrorKind::Invalid);
        assert_eq!(error.category, ErrorCategory::Invalid);
        assert_eq!(error.code, "validation_error");
        assert!(error.message.contains("limit must be between 1 and 50000"));
    }
    assert!(seen.lock().unwrap().is_empty());
}

#[test]
fn empty_filename_star_falls_back_to_filename_or_none() {
    use crate::files::content_disposition_file_name;
    assert_eq!(content_disposition_file_name("attachment; filename*=UTF-8''"), None);
    assert_eq!(content_disposition_file_name("attachment; filename*=UTF-8''; filename=\"fallback.ndjson\""), Some(String::from("fallback.ndjson")));
    assert_eq!(content_disposition_file_name("attachment; filename*=UTF-8''hello%20world.json"), Some(String::from("hello world.json")));
}
