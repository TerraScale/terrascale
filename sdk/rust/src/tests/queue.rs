use serde::{Deserialize, Serialize};
use serde_json::json;
use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
use std::sync::{Arc, Mutex};
use std::time::Duration;
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::{TcpListener, TcpStream};
use tokio::sync::Notify;

use crate::{AckMessage, ClientOptions, ConsumeOptions, QueueMessage, ReceiveOptions, TerraScaleClient, LEASE_LOST, MAX_QUEUE_BATCH_MESSAGES};

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
struct Payload {
    id: String,
}

async fn read_req(stream: &mut TcpStream) -> Option<(String, String)> {
    let mut buf = Vec::new();
    let mut tmp = [0u8; 4096];
    let head_end = loop {
        let n = stream.read(&mut tmp).await.ok()?;
        if n == 0 {
            return None;
        }
        buf.extend_from_slice(&tmp[..n]);
        if let Some(pos) = buf.windows(4).position(|w| w == b"\r\n\r\n") {
            break pos + 4;
        }
    };
    let head = String::from_utf8_lossy(&buf[..head_end]).into_owned();
    let len = head
        .lines()
        .find_map(|line| {
            let lower = line.to_ascii_lowercase();
            lower.strip_prefix("content-length:").and_then(|v| v.trim().parse::<usize>().ok())
        })
        .unwrap_or(0);
    while buf.len() < head_end + len {
        let n = stream.read(&mut tmp).await.ok()?;
        if n == 0 {
            break;
        }
        buf.extend_from_slice(&tmp[..n]);
    }
    let path = head.split_whitespace().nth(1)?.to_owned();
    let body = String::from_utf8_lossy(&buf[head_end..]).into_owned();
    Some((path, body))
}

async fn send_json(stream: &mut TcpStream, status: u16, body: &str) {
    let resp = format!(
        "HTTP/1.1 {status} OK\r\ncontent-type: application/json\r\ncontent-length: {}\r\nconnection: keep-alive\r\n\r\n{body}",
        body.len()
    );
    let _ = stream.write_all(resp.as_bytes()).await;
}

#[tokio::test]
async fn ack_batch_and_wire_fast_paths() {
    let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
    let url = format!("http://{}", listener.local_addr().unwrap());
    let seen = Arc::new(Mutex::new(Vec::<(String, String)>::new()));
    let seen_srv = seen.clone();
    tokio::spawn(async move {
        while let Ok((mut stream, _)) = listener.accept().await {
            let seen_srv = seen_srv.clone();
            tokio::spawn(async move {
                while let Some((path, body)) = read_req(&mut stream).await {
                    seen_srv.lock().unwrap().push((path.clone(), body));
                    if path.ends_with("/send") {
                        send_json(&mut stream, 200, r#"{"id":"m1","duplicate":false}"#).await;
                    } else if path.ends_with("/batch") && !path.ends_with("/ack/batch") {
                        send_json(&mut stream, 200, r#"{"messages":[{"id":"m1","duplicate":false},{"id":"m2","duplicate":true}]}"#).await;
                    } else if path.ends_with("/receive") {
                        send_json(&mut stream, 200, r#"{"messages":[{"id":"m1","body":{"id":"m1"},"attempt":1,"enqueuedAt":"2026-01-01T00:00:00Z","lease":"l1","expiresAt":"2026-01-01T00:00:30Z"}]}"#).await;
                    } else if path.ends_with("/ack/batch") {
                        send_json(&mut stream, 200, r#"{"acknowledged":1,"lost":["m2"]}"#).await;
                    } else {
                        send_json(&mut stream, 200, r#"{"id":"m1","expiresAt":"2026-01-01T00:01:00Z"}"#).await;
                    }
                }
            });
        }
    });

    let client = TerraScaleClient::new(ClientOptions::new(&url).api_key("ts_key_test").max_attempts(1)).unwrap();
    let q = client.db("main").queue("jobs");
    let sent = q.send(&Payload { id: "m1".into() }, None, None).await.unwrap();
    assert_eq!(sent.id, "m1");
    let batch = q.send_batch(&[QueueMessage::new(Payload { id: "m1".into() }), QueueMessage::new(Payload { id: "m2".into() })], None).await.unwrap();
    assert_eq!(batch.len(), 2);
    let ds = q.receive::<Payload>(&ReceiveOptions { limit: Some(1), ..Default::default() }, None).await.unwrap();
    assert_eq!(ds[0].body.id, "m1");
    let ack = q.ack_batch(&[AckMessage::new("m1", "l1"), AckMessage::new("m2", "l2")], None).await.unwrap();
    assert_eq!(ack.acknowledged, 1);
    assert_eq!(ack.lost, vec!["m2"]);
    assert!(q.ack_batch(&[], None).await.is_err());
    let too_many: Vec<AckMessage> = (0..=MAX_QUEUE_BATCH_MESSAGES).map(|i| AckMessage::new(format!("m{i}"), "l")).collect();
    assert!(q.ack_batch(&too_many, None).await.is_err());
    assert!(q.ack_batch(&[AckMessage::new("m1", "")], None).await.is_err());
    let recorded = seen.lock().unwrap();
    assert_eq!(recorded[0].1, r#"{"body":{"id":"m1"}}"#);
    assert_eq!(recorded[1].1, r#"{"messages":[{"body":{"id":"m1"}},{"body":{"id":"m2"}}]}"#);
}

#[tokio::test]
async fn consume_until_batches_acks_retries_renews_and_stops_cleanly() {
    let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
    let url = format!("http://{}", listener.local_addr().unwrap());
    let batch_idx = Arc::new(AtomicUsize::new(0));
    let acked = Arc::new(Mutex::new(Vec::<String>::new()));
    let retried = Arc::new(Mutex::new(Vec::<String>::new()));
    let extended = Arc::new(Mutex::new(Vec::<String>::new()));

    let bi = batch_idx.clone();
    let ak = acked.clone();
    let rt = retried.clone();
    let ex = extended.clone();
    tokio::spawn(async move {
        while let Ok((mut stream, _)) = listener.accept().await {
            let bi = bi.clone();
            let ak = ak.clone();
            let rt = rt.clone();
            let ex = ex.clone();
            tokio::spawn(async move {
                while let Some((path, body)) = read_req(&mut stream).await {
                    if path.ends_with("/receive") {
                        let idx = bi.fetch_add(1, Ordering::AcqRel);
                        if idx == 0 {
                            let msgs = json!({
                                "messages": [
                                    {"id": "slow1", "body": {"id": "slow1"}, "attempt": 1, "enqueuedAt": "t", "lease": "l3", "expiresAt": "t"},
                                    {"id": "ok1", "body": {"id": "ok1"}, "attempt": 1, "enqueuedAt": "t", "lease": "l1", "expiresAt": "t"},
                                    {"id": "fail1", "body": {"id": "fail1"}, "attempt": 1, "enqueuedAt": "t", "lease": "l2", "expiresAt": "t"},
                                    {"id": "wait1", "body": {"id": "wait1"}, "attempt": 1, "enqueuedAt": "t", "lease": "l4", "expiresAt": "t"}
                                ]
                            });
                            send_json(&mut stream, 200, &msgs.to_string()).await;
                        } else {
                            tokio::time::sleep(Duration::from_secs(5)).await;
                        }
                    } else if path.ends_with("/ack/batch") {
                        let v: serde_json::Value = serde_json::from_str(&body).unwrap_or_default();
                        let count = v["messages"].as_array().map_or(0, |arr| {
                            let mut g = ak.lock().unwrap();
                            for m in arr {
                                if let Some(id) = m["id"].as_str() {
                                    g.push(id.to_owned());
                                }
                            }
                            arr.len()
                        });
                        send_json(&mut stream, 200, &format!(r#"{{"acknowledged":{count},"lost":[]}}"#)).await;
                    } else if path.ends_with("/retry") {
                        let v: serde_json::Value = serde_json::from_str(&body).unwrap_or_default();
                        if let Some(id) = v["id"].as_str() {
                            let err = v["error"].as_str().unwrap_or("");
                            rt.lock().unwrap().push(format!("{id}:{err}"));
                        }
                        send_json(&mut stream, 200, r#"{"id":"x"}"#).await;
                    } else if path.ends_with("/extend") {
                        let v: serde_json::Value = serde_json::from_str(&body).unwrap_or_default();
                        if let Some(id) = v["id"].as_str() {
                            ex.lock().unwrap().push(id.to_owned());
                        }
                        send_json(&mut stream, 200, r#"{"id":"x","expiresAt":"t"}"#).await;
                    }
                }
            });
        }
    });

    let client = TerraScaleClient::new(ClientOptions::new(&url).api_key("ts_key_test").max_attempts(1)).unwrap();
    let q = client.db("main").queue("jobs");
    let stop = Arc::new(Notify::new());
    let release = Arc::new(Notify::new());
    let slow_started = Arc::new(Notify::new());

    let stop_h = stop.clone();
    let rel_h = release.clone();
    let slow_h = slow_started.clone();
    let task = tokio::spawn(async move {
        let opts = ConsumeOptions {
            batch: Some(4),
            concurrency: Some(1),
            wait: Some(Duration::from_secs(5)),
            visibility: Some(Duration::from_secs(1)),
            ..Default::default()
        };
        q.consume_until::<Payload, _, _, String, _>(
            move |d| {
                let rel = rel_h.clone();
                let slow = slow_h.clone();
                async move {
                    match d.body.id.as_str() {
                        "fail1" => Err("bad payload".to_owned()),
                        "slow1" => {
                            slow.notify_one();
                            rel.notified().await;
                            Ok(())
                        }
                        _ => Ok(()),
                    }
                }
            },
            opts,
            stop_h.notified(),
        )
        .await
    });

    slow_started.notified().await;
    tokio::time::sleep(Duration::from_millis(650)).await;
    stop.notify_one();
    release.notify_one();
    task.await.unwrap().unwrap();

    let acked = acked.lock().unwrap().clone();
    let retried = retried.lock().unwrap().clone();
    let extended = extended.lock().unwrap().clone();
    assert!(acked.contains(&"slow1".to_owned()), "acked={acked:?}");
    assert!(!acked.contains(&"ok1".to_owned()), "unstarted prefetched message should not be acked: {acked:?}");
    assert!(!acked.contains(&"fail1".to_owned()), "acked={acked:?}");
    assert!(!acked.contains(&"wait1".to_owned()), "unstarted prefetched message should not be acked: {acked:?}");
    assert!(retried.is_empty(), "unstarted fail1 should not be retried: {retried:?}");
    assert!(extended.contains(&"slow1".to_owned()), "extended={extended:?}");
    assert!(extended.contains(&"wait1".to_owned()), "prefetched message wait1 not renewed: {extended:?}");
}

#[tokio::test]
async fn consume_until_retries_failed_and_batches_acks() {
    let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
    let url = format!("http://{}", listener.local_addr().unwrap());
    let batch_idx = Arc::new(AtomicUsize::new(0));
    let acked = Arc::new(Mutex::new(Vec::<String>::new()));
    let retried = Arc::new(Mutex::new(Vec::<String>::new()));
    let seen_count = Arc::new(AtomicUsize::new(0));
    let stop = Arc::new(Notify::new());
    let bi = batch_idx.clone();
    let ak = acked.clone();
    let rt = retried.clone();
    tokio::spawn(async move {
        while let Ok((mut stream, _)) = listener.accept().await {
            let bi = bi.clone();
            let ak = ak.clone();
            let rt = rt.clone();
            tokio::spawn(async move {
                while let Some((path, body)) = read_req(&mut stream).await {
                    if path.ends_with("/receive") {
                        let idx = bi.fetch_add(1, Ordering::AcqRel);
                        if idx == 0 {
                            let msgs = json!({
                                "messages": [
                                    {"id": "ok1", "body": {"id": "ok1"}, "attempt": 1, "enqueuedAt": "t", "lease": "l1", "expiresAt": "t"},
                                    {"id": "ok2", "body": {"id": "ok2"}, "attempt": 1, "enqueuedAt": "t", "lease": "l2", "expiresAt": "t"},
                                    {"id": "fail1", "body": {"id": "fail1"}, "attempt": 1, "enqueuedAt": "t", "lease": "l3", "expiresAt": "t"}
                                ]
                            });
                            send_json(&mut stream, 200, &msgs.to_string()).await;
                        } else {
                            tokio::time::sleep(Duration::from_secs(5)).await;
                        }
                    } else if path.ends_with("/ack/batch") {
                        let v: serde_json::Value = serde_json::from_str(&body).unwrap_or_default();
                        let count = v["messages"].as_array().map_or(0, |arr| {
                            let mut g = ak.lock().unwrap();
                            for m in arr {
                                if let Some(id) = m["id"].as_str() {
                                    g.push(id.to_owned());
                                }
                            }
                            arr.len()
                        });
                        send_json(&mut stream, 200, &format!(r#"{{"acknowledged":{count},"lost":[]}}"#)).await;
                    } else if path.ends_with("/retry") {
                        let v: serde_json::Value = serde_json::from_str(&body).unwrap_or_default();
                        if let Some(id) = v["id"].as_str() {
                            let err = v["error"].as_str().unwrap_or("");
                            rt.lock().unwrap().push(format!("{id}:{err}"));
                        }
                        send_json(&mut stream, 200, r#"{"id":"x"}"#).await;
                    }
                }
            });
        }
    });
    let client = TerraScaleClient::new(ClientOptions::new(&url).api_key("ts_key_test").max_attempts(1)).unwrap();
    let q = client.db("main").queue("jobs");
    let sc = seen_count.clone();
    let stop_h = stop.clone();
    let stop_wait = stop.clone();
    let opts = ConsumeOptions {
        batch: Some(3),
        concurrency: Some(3),
        wait: Some(Duration::from_secs(5)),
        ..Default::default()
    };
    q.consume_until::<Payload, _, _, String, _>(
        move |d| {
            let sc = sc.clone();
            let stop_h = stop_h.clone();
            async move {
                if sc.fetch_add(1, Ordering::AcqRel) + 1 >= 3 {
                    stop_h.notify_one();
                }
                if d.body.id == "fail1" {
                    Err("bad payload".to_owned())
                } else {
                    Ok(())
                }
            }
        },
        opts,
        stop_wait.notified(),
    )
    .await
    .unwrap();
    let acked = acked.lock().unwrap().clone();
    let retried = retried.lock().unwrap().clone();
    assert_eq!(acked.len(), 2, "acked={acked:?}");
    assert!(acked.contains(&"ok1".to_owned()) && acked.contains(&"ok2".to_owned()));
    assert_eq!(retried.len(), 1, "retried={retried:?}");
    assert!(retried[0].starts_with("fail1:") && retried[0].contains("bad payload"), "retried={retried:?}");
}

#[tokio::test]
async fn consume_until_does_not_ack_or_retry_lost_lease() {
    let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
    let url = format!("http://{}", listener.local_addr().unwrap());
    let sent_once = Arc::new(AtomicBool::new(false));
    let acked = Arc::new(AtomicUsize::new(0));
    let retried = Arc::new(AtomicUsize::new(0));
    let saw_lost = Arc::new(AtomicBool::new(false));
    let s1 = sent_once.clone();
    let ak = acked.clone();
    let rt = retried.clone();
    tokio::spawn(async move {
        while let Ok((mut stream, _)) = listener.accept().await {
            let s1 = s1.clone();
            let ak = ak.clone();
            let rt = rt.clone();
            tokio::spawn(async move {
                while let Some((path, _)) = read_req(&mut stream).await {
                    if path.ends_with("/receive") {
                        if !s1.swap(true, Ordering::AcqRel) {
                            send_json(&mut stream, 200, r#"{"messages":[{"id":"lost1","body":{"id":"lost1"},"attempt":1,"enqueuedAt":"t","lease":"l1","expiresAt":"t"}]}"#).await;
                        } else {
                            tokio::time::sleep(Duration::from_secs(5)).await;
                        }
                    } else if path.ends_with("/extend") {
                        send_json(&mut stream, 409, r#"{"code":"lease_lost","message":"gone"}"#).await;
                    } else if path.ends_with("/ack/batch") {
                        ak.fetch_add(1, Ordering::Relaxed);
                        send_json(&mut stream, 200, r#"{"acknowledged":1,"lost":[]}"#).await;
                    } else if path.ends_with("/retry") {
                        rt.fetch_add(1, Ordering::Relaxed);
                        send_json(&mut stream, 200, r#"{"id":"lost1"}"#).await;
                    }
                }
            });
        }
    });

    let client = TerraScaleClient::new(ClientOptions::new(&url).api_key("ts_key_test").max_attempts(1)).unwrap();
    let q = client.db("main").queue("jobs");
    let stop = Arc::new(Notify::new());
    let stop_h = stop.clone();
    let saw = saw_lost.clone();
    let opts = ConsumeOptions {
        batch: Some(1),
        concurrency: Some(1),
        wait: Some(Duration::from_secs(5)),
        visibility: Some(Duration::from_secs(1)),
        on_error: Some(Arc::new(move |err| {
            if err.code == LEASE_LOST {
                saw.store(true, Ordering::Release);
                stop_h.notify_one();
            }
        })),
        ..Default::default()
    };
    let res = q
        .consume_until::<Payload, _, _, String, _>(
            |_| async {
                tokio::time::sleep(Duration::from_secs(5)).await;
                Ok(())
            },
            opts,
            stop.notified(),
        )
        .await;
    assert!(res.is_ok());
    assert!(saw_lost.load(Ordering::Acquire));
    assert_eq!(acked.load(Ordering::Relaxed), 0);
    assert_eq!(retried.load(Ordering::Relaxed), 0);
}
