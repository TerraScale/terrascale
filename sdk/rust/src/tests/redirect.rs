use serde_json::{json, Value};
use std::sync::{Arc, Mutex};
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::TcpListener;

use crate::client::{ClientOptions, TerraScaleClient};
use crate::error::{SdkError, REDIRECTED};
use crate::filter::Filter;
use crate::live::{LiveInsertOptions, LiveSessionOptions};

const DOC: &str = r#"{"id":"a","createdAt":"c","updatedAt":"u","data":{},"deleted":true}"#;

type Heads = Arc<Mutex<Vec<String>>>;

async fn serve(answer: impl Fn(&str) -> String + Send + Sync + 'static) -> (u16, Heads) {
    let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
    let port = listener.local_addr().unwrap().port();
    let heads = Heads::default();
    let seen = heads.clone();
    let answer = Arc::new(answer);
    tokio::spawn(async move {
        while let Ok((mut stream, _)) = listener.accept().await {
            let (seen, answer) = (seen.clone(), answer.clone());
            tokio::spawn(async move {
                let mut received = Vec::new();
                let mut chunk = [0u8; 4096];
                while !received.windows(4).any(|window| window == b"\r\n\r\n") {
                    match stream.read(&mut chunk).await {
                        Ok(read) if read > 0 => received.extend_from_slice(&chunk[..read]),
                        _ => return,
                    }
                }
                let head = String::from_utf8_lossy(&received).to_ascii_lowercase();
                let path = head.split_whitespace().nth(1).unwrap().to_owned();
                seen.lock().unwrap().push(head);
                let _ = stream.write_all(answer(&path).as_bytes()).await;
                let _ = stream.shutdown().await;
                while matches!(stream.read(&mut chunk).await, Ok(read) if read > 0) {}
            });
        }
    });
    (port, heads)
}

async fn writes(client: &TerraScaleClient) -> Vec<(&'static str, Option<SdkError>)> {
    let db = client.db("d");
    let things = db.collection::<Value>("c");
    let files = client.files(Some("p"));
    let live = db.live(LiveSessionOptions::default());
    let data = json!({ "n": 1 });
    let filter = Filter::eq("n", 1);
    vec![
        ("insert", things.insert(&data, None).await.err()),
        ("update", things.update("a", &data, None).await.err()),
        ("upsert", things.upsert("a", &data, None).await.err()),
        ("delete", things.delete("a", None).await.err()),
        ("bulk insert", things.bulk_insert(&[&data], None).await.err()),
        ("bulk update", things.bulk_update(&filter, &data, None).await.err()),
        ("bulk delete", things.bulk_delete(&filter, None).await.err()),
        ("live insert", live.mutate().insert("c", &data, LiveInsertOptions::default()).written().await.err()),
        ("live delete", live.mutate().delete("c", "a", None).written().await.err()),
        ("put file", files.put("b", "k", "text", None).await.err()),
        ("delete file", files.delete("b", "k", None).await.err()),
        ("create bucket", files.create_bucket("b", None).await.err()),
    ]
}

#[tokio::test]
async fn writes_do_not_follow_redirects() {
    let (port, landed) =
        serve(|_| format!("HTTP/1.1 200 OK\r\ncontent-type: application/json\r\ncontent-length: {}\r\nconnection: close\r\n\r\n{DOC}", DOC.len())).await;
    let address = format!("http://localhost:{port}");
    for status in [301, 302, 303, 307, 308] {
        let target = address.clone();
        let (source, _) = serve(move |path| {
            format!("HTTP/1.1 {status} Moved\r\nlocation: {target}{path}\r\ncontent-length: 0\r\nconnection: close\r\n\r\n")
        })
        .await;
        let options = || ClientOptions::new(format!("http://127.0.0.1:{source}")).api_key("secret");
        let client = TerraScaleClient::new(options()).unwrap();
        for (name, error) in writes(&client).await {
            let error = error.unwrap_or_else(|| panic!("{status} {name} was reported as saved"));
            assert_eq!(error.message, format!("This address redirects to {address}. Use that as the base URL."), "{status} {name}");
            assert_eq!((error.code.as_str(), error.status, error.is_outcome_unknown()), (REDIRECTED, Some(status), false), "{status} {name}");
        }
        assert!(landed.lock().unwrap().is_empty(), "{status}: {landed:?}");

        client.db("d").collection::<Value>("c").get("a", None).await.unwrap();
        let read = std::mem::take(&mut *landed.lock().unwrap());
        assert_eq!(read.len(), 1);
        assert!(read[0].starts_with("get /databases/d/collections/c/documents/a ") && !read[0].contains("secret"), "{read:?}");

        let following = TerraScaleClient::new(options().http_client(reqwest::Client::new())).unwrap();
        for (name, error) in writes(&following).await {
            let error = error.unwrap_or_else(|| panic!("{status} {name} was reported as saved"));
            assert!(error.code == REDIRECTED && (error.is_outcome_unknown() || error.status == Some(status)), "{status} {name}: {error:?}");
        }
        landed.lock().unwrap().clear();
    }
}
