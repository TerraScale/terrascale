use std::sync::{Arc, Mutex};
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::{TcpListener, TcpStream};
use tokio::sync::mpsc;

#[derive(Debug, Clone)]
pub(crate) struct Recorded {
    pub path: String,
    pub head: String,
    pub body: String,
}

pub(crate) struct MockServer {
    pub url: String,
    pub frames: mpsc::UnboundedSender<String>,
    pub requests: Arc<Mutex<Vec<Recorded>>>,
}

impl MockServer {
    pub fn send(&self, sse: String) {
        self.frames.send(sse).unwrap();
    }

    pub fn live_requests(&self) -> Vec<Recorded> {
        self.requests.lock().unwrap().iter().filter(|r| r.path.ends_with("/live")).cloned().collect()
    }
}

type Frames = Arc<tokio::sync::Mutex<mpsc::UnboundedReceiver<String>>>;

async fn read_request(stream: &mut TcpStream) -> Option<Recorded> {
    let mut buffer = Vec::new();
    let mut chunk = [0u8; 4096];
    let header_end = loop {
        let read = stream.read(&mut chunk).await.ok()?;
        if read == 0 {
            return None;
        }
        buffer.extend_from_slice(&chunk[..read]);
        if let Some(index) = buffer.windows(4).position(|w| w == b"\r\n\r\n") {
            break index + 4;
        }
    };
    let head = String::from_utf8_lossy(&buffer[..header_end]).into_owned();
    let length = head
        .lines()
        .find_map(|line| line.to_ascii_lowercase().strip_prefix("content-length:").map(|v| v.trim().parse::<usize>().unwrap_or(0)))
        .unwrap_or(0);
    while buffer.len() < header_end + length {
        let read = stream.read(&mut chunk).await.ok()?;
        if read == 0 {
            break;
        }
        buffer.extend_from_slice(&chunk[..read]);
    }
    let mut parts = head.split_whitespace();
    parts.next()?;
    let path = parts.next()?.to_owned();
    let body = String::from_utf8_lossy(&buffer[header_end..]).into_owned();
    Some(Recorded { path, head: head.to_ascii_lowercase(), body })
}

async fn serve(mut stream: TcpStream, frames: Frames, requests: Arc<Mutex<Vec<Recorded>>>, bookmark: &'static str) {
    let Some(request) = read_request(&mut stream).await else {
        return;
    };
    requests.lock().unwrap().push(request.clone());
    if request.path.ends_with("/live") {
        let head = "HTTP/1.1 200 OK\r\ncontent-type: text/event-stream\r\ncache-control: no-store\r\nconnection: close\r\n\r\n";
        if stream.write_all(head.as_bytes()).await.is_err() {
            return;
        }
        let mut receiver = frames.lock().await;
        while let Some(frame) = receiver.recv().await {
            if stream.write_all(frame.as_bytes()).await.is_err() || stream.flush().await.is_err() {
                return;
            }
        }
        return;
    }
    let payload: serde_json::Value = serde_json::from_str(&request.body).unwrap_or_default();
    let id = payload.get("id").and_then(|v| v.as_str()).unwrap_or("x").to_owned();
    let mut data = payload.as_object().cloned().unwrap_or_default();
    data.remove("id");
    let body = serde_json::json!({"id": id, "createdAt": "c", "updatedAt": "u", "data": data}).to_string();
    let response = format!(
        "HTTP/1.1 200 OK\r\ncontent-type: application/json\r\nx-terrascale-bookmark: {bookmark}\r\ncontent-length: {}\r\nconnection: close\r\n\r\n{body}",
        body.len()
    );
    let _ = stream.write_all(response.as_bytes()).await;
}

pub(crate) async fn start(bookmark: &'static str) -> MockServer {
    let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
    let url = format!("http://{}", listener.local_addr().unwrap());
    let (tx, rx) = mpsc::unbounded_channel();
    let frames: Frames = Arc::new(tokio::sync::Mutex::new(rx));
    let requests = Arc::new(Mutex::new(Vec::new()));
    let recorded = requests.clone();
    tokio::spawn(async move {
        while let Ok((stream, _)) = listener.accept().await {
            tokio::spawn(serve(stream, frames.clone(), recorded.clone(), bookmark));
        }
    });
    MockServer { url, frames: tx, requests }
}

pub(crate) fn live_frame(frame: serde_json::Value) -> String {
    format!("event: live\ndata: {frame}\n\n")
}
