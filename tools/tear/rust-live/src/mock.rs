use serde_json::{json, Map, Value};
use std::collections::BTreeMap;
use std::sync::{Arc, Mutex, MutexGuard, PoisonError};
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::{TcpListener, TcpStream};
use tokio::sync::mpsc;

#[derive(Debug, Clone)]
pub struct Doc {
    pub data: Value,
    pub hash: String,
}

#[derive(Debug, Clone)]
pub struct PendingDoc {
    pub data: Value,
    pub ack_seq: u64,
}

#[derive(Debug)]
pub enum Frame {
    Data(String),
    Kick,
}

#[derive(Debug)]
pub struct Conn {
    pub id: u64,
    pub names: Vec<String>,
    pub tx: mpsc::UnboundedSender<Frame>,
}

#[derive(Debug)]
pub struct ServerState {
    pub docs: BTreeMap<String, Doc>,
    pub pending: BTreeMap<String, PendingDoc>,
    pub frame_seq: u64,
    pub ack_counter: u64,
    pub confirmed_seq: u64,
    pub reject_next: bool,
    pub bug: bool,
    pub conns: Vec<Conn>,
    pub next_conn: u64,
}

pub type Server = Arc<Mutex<ServerState>>;

pub fn lock(server: &Server) -> MutexGuard<'_, ServerState> {
    server.lock().unwrap_or_else(PoisonError::into_inner)
}

pub fn new_server(bug: bool) -> Server {
    Arc::new(Mutex::new(ServerState {
        docs: BTreeMap::new(),
        pending: BTreeMap::new(),
        frame_seq: 0,
        ack_counter: 0,
        confirmed_seq: 0,
        reject_next: false,
        bug,
        conns: Vec::new(),
        next_conn: 0,
    }))
}

fn row_json(id: &str, doc: &Doc) -> Value {
    json!({"id": id, "h": doc.hash, "createdAt": "c", "updatedAt": "u", "data": doc.data})
}

fn watermark(state: &ServerState) -> Value {
    json!({"e": 1, "n": "n1", "s": state.frame_seq, "vv": {"n1": state.confirmed_seq}})
}

fn frame_for_names(state: &ServerState, names: &[String], delta: &Value) -> String {
    let mut queries = Map::new();
    for name in names {
        queries.insert(name.clone(), delta.clone());
    }
    format!("event: live\ndata: {}\n\n", json!({"w": watermark(state), "q": Value::Object(queries)}))
}

fn broadcast_locked(state: &mut ServerState, delta: &Value) {
    state.frame_seq += 1;
    for conn in &state.conns {
        let _ = conn.tx.send(Frame::Data(frame_for_names(state, &conn.names, delta)));
    }
}

fn reset_delta(state: &ServerState) -> Value {
    let put: Vec<Value> = state.docs.iter().map(|(id, doc)| row_json(id, doc)).collect();
    json!({"reset": true, "total": state.docs.len(), "put": put})
}

pub fn server_ids(server: &Server) -> Vec<String> {
    lock(server).docs.keys().cloned().collect()
}

pub fn put_doc(server: &Server, id: &str, data: Value) -> bool {
    let mut state = lock(server);
    let existed = state.docs.contains_key(id);
    state.frame_seq += 1;
    let seq = state.frame_seq;
    let doc = Doc { data, hash: format!("h{seq}") };
    state.docs.insert(id.to_owned(), doc.clone());
    let delta = if state.bug {
        json!({"put": []})
    } else {
        json!({"put": [row_json(id, &doc)], "total": state.docs.len()})
    };
    broadcast_locked(&mut state, &delta);
    existed
}

pub fn remove_doc(server: &Server, id: &str) -> bool {
    let mut state = lock(server);
    if state.docs.remove(id).is_none() {
        return false;
    }
    let delta = json!({"rm": [id], "total": state.docs.len()});
    broadcast_locked(&mut state, &delta);
    true
}

pub fn confirm_doc(server: &Server, id: &str) -> bool {
    let mut state = lock(server);
    let Some(pending) = state.pending.remove(id) else {
        return false;
    };
    if pending.ack_seq > state.confirmed_seq {
        state.confirmed_seq = pending.ack_seq;
    }
    state.frame_seq += 1;
    let seq = state.frame_seq;
    let doc = Doc { data: pending.data, hash: format!("h{seq}") };
    state.docs.insert(id.to_owned(), doc.clone());
    let delta = json!({"put": [row_json(id, &doc)], "total": state.docs.len()});
    broadcast_locked(&mut state, &delta);
    true
}

pub fn kick_all(server: &Server) {
    let state = lock(server);
    for conn in &state.conns {
        let _ = conn.tx.send(Frame::Kick);
    }
}

pub fn set_reject_next(server: &Server) {
    lock(server).reject_next = true;
}

struct Recorded {
    method: String,
    path: String,
    body: String,
}

async fn read_request(stream: &mut TcpStream) -> Option<Recorded> {
    let mut buffer: Vec<u8> = Vec::new();
    let mut chunk = [0u8; 4096];
    let header_end = loop {
        let read = stream.read(&mut chunk).await.ok()?;
        if read == 0 {
            return None;
        }
        buffer.extend_from_slice(chunk.get(..read)?);
        if let Some(index) = buffer.windows(4).position(|w| w == b"\r\n\r\n") {
            break index + 4;
        }
        if buffer.len() > 1_048_576 {
            return None;
        }
    };
    let head = String::from_utf8_lossy(buffer.get(..header_end)?).into_owned();
    let length = head
        .lines()
        .find_map(|line| {
            let lower = line.to_ascii_lowercase();
            lower.strip_prefix("content-length:").map(|v| v.trim().parse::<usize>().unwrap_or(0))
        })
        .unwrap_or(0);
    while buffer.len() < header_end + length {
        let read = stream.read(&mut chunk).await.ok()?;
        if read == 0 {
            break;
        }
        buffer.extend_from_slice(chunk.get(..read)?);
    }
    let mut parts = head.split_whitespace();
    let method = parts.next()?.to_owned();
    let path = parts.next()?.to_owned();
    let body = buffer.get(header_end..).map(|bytes| String::from_utf8_lossy(bytes).into_owned()).unwrap_or_default();
    Some(Recorded { method, path, body })
}

async fn write_json(stream: &mut TcpStream, status: &str, body: &str, bookmark: Option<&str>) {
    let bookmark_line = bookmark.map_or_else(String::new, |value| format!("x-terrascale-bookmark: {value}\r\n"));
    let response = format!(
        "HTTP/1.1 {status}\r\ncontent-type: application/json\r\n{bookmark_line}content-length: {}\r\nconnection: close\r\n\r\n{body}",
        body.len()
    );
    let _ = stream.write_all(response.as_bytes()).await;
    let _ = stream.flush().await;
}

async fn handle_live(stream: &mut TcpStream, server: Server, request: &Recorded) {
    let body: Value = serde_json::from_str(&request.body).unwrap_or(Value::Null);
    let mut names: Vec<String> = body
        .get("queries")
        .and_then(Value::as_object)
        .map(|queries| queries.keys().cloned().collect())
        .unwrap_or_default();
    names.sort();
    let head = "HTTP/1.1 200 OK\r\ncontent-type: text/event-stream\r\ncache-control: no-store\r\nconnection: close\r\n\r\n";
    if stream.write_all(head.as_bytes()).await.is_err() {
        return;
    }
    let (tx, mut rx) = mpsc::unbounded_channel::<Frame>();
    let conn_id = {
        let mut state = lock(&server);
        state.next_conn += 1;
        let id = state.next_conn;
        state.conns.push(Conn { id, names: names.clone(), tx });
        id
    };
    let reset = {
        let state = lock(&server);
        frame_for_names(&state, &names, &reset_delta(&state))
    };
    let _ = stream.write_all(reset.as_bytes()).await;
    let _ = stream.flush().await;
    while let Some(frame) = rx.recv().await {
        match frame {
            Frame::Data(text) => {
                if stream.write_all(text.as_bytes()).await.is_err() || stream.flush().await.is_err() {
                    break;
                }
            }
            Frame::Kick => break,
        }
    }
    let mut state = lock(&server);
    state.conns.retain(|conn| conn.id != conn_id);
}

async fn handle_write(stream: &mut TcpStream, server: Server, request: &Recorded) {
    let payload: Value = serde_json::from_str(&request.body).unwrap_or_default();
    let mut data = payload.as_object().cloned().unwrap_or_default();
    let id = data.remove("id").and_then(|value| value.as_str().map(str::to_owned)).unwrap_or_else(|| "x".to_owned());
    if request.method == "POST" {
        let (status, body, bookmark) = {
            let mut state = lock(&server);
            if state.reject_next {
                state.reject_next = false;
                ("400 Bad Request", json!({"code": "validation_error", "message": "mock rejected"}).to_string(), None)
            } else {
                state.ack_counter += 1;
                let ack_seq = state.ack_counter;
                state
                    .pending
                    .insert(id.clone(), PendingDoc { data: Value::Object(data.clone()), ack_seq });
                let stored = json!({"id": id, "createdAt": "c", "updatedAt": "u", "data": Value::Object(data)});
                ("200 OK", stored.to_string(), Some(format!("n1:{ack_seq}:100")))
            }
        };
        write_json(stream, status, &body, bookmark.as_deref()).await;
        return;
    }
    if request.method == "PATCH" {
        let bookmark = {
            let mut state = lock(&server);
            state.ack_counter += 1;
            format!("n1:{}:100", state.ack_counter)
        };
        let stored = json!({"id": id, "createdAt": "c", "updatedAt": "u", "data": Value::Object(data)});
        write_json(stream, "200 OK", &stored.to_string(), Some(&bookmark)).await;
        return;
    }
    if request.method == "DELETE" {
        let body = json!({"id": id, "deleted": true}).to_string();
        write_json(stream, "200 OK", &body, None).await;
        return;
    }
    write_json(stream, "404 Not Found", &json!({"code": "not_found", "message": "mock route"}).to_string(), None).await;
}

async fn handle_conn(mut stream: TcpStream, server: Server) {
    let Some(request) = read_request(&mut stream).await else {
        return;
    };
    if request.method == "POST" && request.path.ends_with("/live") {
        handle_live(&mut stream, server, &request).await;
    } else {
        handle_write(&mut stream, server, &request).await;
    }
}

pub async fn serve(listener: TcpListener, server: Server) {
    while let Ok((stream, _)) = listener.accept().await {
        tokio::spawn(handle_conn(stream, server.clone()));
    }
}
