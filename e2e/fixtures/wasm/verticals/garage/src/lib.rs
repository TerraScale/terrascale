use serde_json::{json, Value};

#[link(wasm_import_module = "terrascale")]
extern "C" {
    fn input_len() -> usize;
    fn input_read(ptr: *mut u8);
    fn output_write(ptr: *const u8, len: usize);
    fn error_write(ptr: *const u8, len: usize);
    fn response_read(ptr: *mut u8);
    fn ts_db(ptr: *const u8, len: usize) -> usize;
    fn ts_files(ptr: *const u8, len: usize) -> usize;
    fn ts_app_call(ptr: *const u8, len: usize) -> usize;
    fn ts_auth(ptr: *const u8, len: usize) -> usize;
    fn ts_log(ptr: *const u8, len: usize) -> usize;
}

fn encode_frame(meta: &Value, body: &[u8]) -> Vec<u8> {
    let meta_bytes = serde_json::to_vec(meta).unwrap_or_else(|_| b"{}".to_vec());
    let mut frame = Vec::with_capacity(8 + meta_bytes.len() + body.len());
    frame.push(1);
    frame.extend_from_slice(&[0, 0, 0]);
    frame.extend_from_slice(&(meta_bytes.len() as u32).to_le_bytes());
    frame.extend_from_slice(&meta_bytes);
    frame.extend_from_slice(body);
    frame
}

fn decode_frame(frame: &[u8]) -> Option<(Value, &[u8])> {
    if frame.len() < 8 || frame[0] != 1 {
        return None;
    }
    let meta_len = u32::from_le_bytes([frame[4], frame[5], frame[6], frame[7]]) as usize;
    if 8 + meta_len > frame.len() {
        return None;
    }
    let meta = serde_json::from_slice::<Value>(&frame[8..8 + meta_len]).ok()?;
    Some((meta, &frame[8 + meta_len..]))
}

fn call_host(frame: Vec<u8>, f: unsafe extern "C" fn(*const u8, usize) -> usize) -> (Value, Vec<u8>) {
    let len = unsafe { f(frame.as_ptr(), frame.len()) };
    let mut response = vec![0; len];
    if len > 0 {
        unsafe { response_read(response.as_mut_ptr()) };
    }
    match decode_frame(&response) {
        Some((meta, body)) => (meta, body.to_vec()),
        None => (json!({"ok": false, "error": {"code": "internal", "message": "bad host frame", "retryable": false}}), Vec::new()),
    }
}

fn dispatch(handler: fn(Vec<u8>) -> Result<Vec<u8>, &'static str>) -> i32 {
    let mut input = vec![0; unsafe { input_len() }];
    if !input.is_empty() {
        unsafe { input_read(input.as_mut_ptr()) };
    }
    match handler(input) {
        Ok(output) => {
            unsafe { output_write(output.as_ptr(), output.len()) };
            0
        }
        Err(message) => {
            unsafe { error_write(message.as_ptr(), message.len()) };
            1
        }
    }
}

fn write_json(status: u16, payload: Value) -> Vec<u8> {
    let body = serde_json::to_vec(&payload).unwrap_or_else(|_| b"{}".to_vec());
    encode_frame(&json!({"status": status, "headers": [["content-type", "application/json"]]}), &body)
}

fn error_status(reply: &Value) -> u16 {
    match reply.pointer("/error/code").and_then(Value::as_str) {
        Some("invalid_request") => 400,
        Some("not_found") => 404,
        Some("forbidden") | Some("blocked_address") => 403,
        Some("conflict") => 409,
        Some("precondition_failed") => 412,
        Some("limit_exceeded") | Some("quota_exceeded") => 429,
        Some("timeout") => 504,
        _ => 502,
    }
}

fn reply_json(reply: Value) -> Vec<u8> {
    if reply.get("ok").and_then(Value::as_bool) == Some(true) {
        write_json(200, json!({"ok": true, "result": reply.get("result").cloned().unwrap_or(Value::Null)}))
    } else {
        write_json(error_status(&reply), json!({"ok": false, "error": reply.get("error").cloned().unwrap_or(Value::Null)}))
    }
}

fn query_param(query: &str, key: &str) -> Option<String> {
    for part in query.split('&') {
        if let Some((k, v)) = part.split_once('=') {
            if k == key {
                return Some(percent_decode(v));
            }
        }
    }
    None
}

fn percent_decode(input: &str) -> String {
    let bytes = input.as_bytes();
    let mut out = Vec::with_capacity(bytes.len());
    let mut i = 0;
    while i < bytes.len() {
        match bytes[i] {
            b'+' => {
                out.push(b' ');
                i += 1;
            }
            b'%' if i + 2 < bytes.len() => {
                let hex = std::str::from_utf8(&bytes[i + 1..i + 3]).ok().and_then(|s| u8::from_str_radix(s, 16).ok());
                if let Some(b) = hex {
                    out.push(b);
                    i += 3;
                } else {
                    out.push(bytes[i]);
                    i += 1;
                }
            }
            b => {
                out.push(b);
                i += 1;
            }
        }
    }
    String::from_utf8_lossy(&out).into_owned()
}

fn theme_base(meta: &Value) -> &str {
    meta.pointer("/sharedAssets/theme").and_then(Value::as_str).unwrap_or("")
}

#[no_mangle]
pub extern "C" fn describe_manifest() -> i32 {
    dispatch(run_describe_manifest)
}

fn run_describe_manifest(_input: Vec<u8>) -> Result<Vec<u8>, &'static str> {
    Ok(encode_frame(&json!({
        "menu": [
            {
                "id": "jobs",
                "path": "/jobs",
                "icon": "wrench",
                "order": 20,
                "label": {"pt-BR": "Ordens", "en": "Jobs"},
                "permission": "garage.read"
            }
        ],
        "permissions": [
            {"id": "garage.read", "label": "Read jobs"}
        ],
        "tools": [
            {
                "name": "garage_jobs",
                "export": "handle_tool",
                "description": {"pt-BR": "Consulta ordens de servico", "en": "Inspect garage jobs"},
                "input": {
                    "type": "object",
                    "properties": {
                        "op": {"type": "string"},
                        "depth": {"type": "integer"},
                        "nextApp": {"type": "string"},
                        "chain": {"type": "array", "items": {"type": "string"}}
                    },
                    "required": ["op"]
                },
                "permission": "garage.read"
            }
        ]
    }), &[]))
}

#[no_mangle]
pub extern "C" fn handle_tool() -> i32 {
    dispatch(run_handle_tool)
}

fn run_handle_tool(input: Vec<u8>) -> Result<Vec<u8>, &'static str> {
    let Some((meta, _)) = decode_frame(&input) else {
        return Err("invalid ABI frame");
    };
    let payload = meta.get("payload").cloned().unwrap_or_else(|| json!({}));
    let op = payload.get("op").and_then(Value::as_str).unwrap_or("echo");
    if op == "recurse" {
        let depth = payload.get("depth").and_then(Value::as_u64).unwrap_or(0);
        let mut chain: Vec<String> = payload
            .get("chain")
            .and_then(Value::as_array)
            .map(|items| items.iter().filter_map(Value::as_str).map(ToOwned::to_owned).collect())
            .unwrap_or_default();
        chain.push("garage".to_string());
        let next_app = payload
            .get("nextApp")
            .and_then(Value::as_str)
            .filter(|s| !s.is_empty())
            .unwrap_or("shell");
        let (reply, _) = call_host(
            encode_frame(&json!({
                "op": "call",
                "app": next_app,
                "export": "handle_tool",
                "payload": {"op": "recurse", "depth": depth + 1, "nextApp": "retail", "chain": chain}
            }), &[]),
            ts_app_call,
        );
        if reply.get("ok").and_then(Value::as_bool) != Some(true) {
            return Ok(encode_frame(&json!({
                "result": {
                    "stopped": true,
                    "app": "garage",
                    "depth": depth,
                    "chain": chain,
                    "error": reply.get("error").cloned().unwrap_or(Value::Null)
                }
            }), &[]));
        }
        return Ok(encode_frame(&json!({"result": reply.get("result").cloned().unwrap_or(Value::Null)}), &[]));
    }
    Ok(encode_frame(&json!({
        "result": {
            "app": "garage",
            "caller": meta.get("caller").cloned().unwrap_or(Value::Null),
            "user": meta.get("user").cloned().unwrap_or(Value::Null),
            "tenant": meta.get("tenant").cloned().unwrap_or(Value::Null),
            "payload": payload
        }
    }), &[]))
}

#[no_mangle]
pub extern "C" fn handle() -> i32 {
    dispatch(run_handle)
}

fn run_handle(input: Vec<u8>) -> Result<Vec<u8>, &'static str> {
    let Some((meta, body)) = decode_frame(&input) else {
        return Err("invalid ABI frame");
    };
    let method = meta.get("method").and_then(Value::as_str).unwrap_or("GET");
    let path = meta.get("path").and_then(Value::as_str).unwrap_or("/");
    let query = meta.get("query").and_then(Value::as_str).unwrap_or("");
    let theme = theme_base(&meta);

    if method == "GET" && (path == "/" || path == "/health") {
        return Ok(write_json(200, json!({
            "app": "garage",
            "version": meta.get("version").cloned().unwrap_or(json!("")),
            "mount": meta.get("mount").cloned().unwrap_or(json!("")),
            "path": path,
            "query": query,
            "host": meta.get("host").cloned().unwrap_or(json!("")),
            "tenant": meta.get("tenant").cloned().unwrap_or(Value::Null),
            "user": meta.get("user").cloned().unwrap_or(Value::Null),
            "sharedAssets": meta.get("sharedAssets").cloned().unwrap_or(Value::Null)
        })));
    }

    if method == "GET" && path == "/theme" {
        let html = format!("<!doctype html><html><head><link rel=\"stylesheet\" href=\"{theme}/theme.css\"></head><body data-app=\"garage\">garage</body></html>");
        return Ok(encode_frame(&json!({
            "status": 200,
            "headers": [["content-type", "text/html; charset=utf-8"], ["x-theme-base", theme]]
        }), html.as_bytes()));
    }

    if method == "POST" && path == "/jobs" {
        let Ok(payload) = serde_json::from_slice::<Value>(body) else {
            return Ok(write_json(400, json!({"error": "invalid_json"})));
        };
        let mut req = json!({
            "op": "insert",
            "database": "main",
            "collection": "jobs",
            "data": payload.get("data").cloned().unwrap_or(json!({}))
        });
        if let Some(id) = payload.get("id").and_then(Value::as_str) {
            req["id"] = json!(id);
        }
        let (reply, _) = call_host(encode_frame(&req, &[]), ts_db);
        return Ok(reply_json(reply));
    }

    if method == "GET" && path == "/jobs" {
        let req = match query_param(query, "id") {
            Some(id) => json!({"op": "get", "database": "main", "collection": "jobs", "id": id}),
            None => json!({"op": "query", "database": "main", "collection": "jobs", "limit": 20}),
        };
        let (reply, _) = call_host(encode_frame(&req, &[]), ts_db);
        return Ok(reply_json(reply));
    }

    if method == "POST" && path == "/files" {
        let key = query_param(query, "key").unwrap_or_default();
        let ct = query_param(query, "contentType").unwrap_or_else(|| "application/octet-stream".to_string());
        let (reply, _) = call_host(encode_frame(&json!({"op": "put", "bucket": "files", "key": key, "contentType": ct}), body), ts_files);
        return Ok(reply_json(reply));
    }

    if method == "GET" && path == "/files" {
        let key = query_param(query, "key").unwrap_or_default();
        let (reply, data) = call_host(encode_frame(&json!({"op": "get", "bucket": "files", "key": key}), &[]), ts_files);
        if reply.get("ok").and_then(Value::as_bool) != Some(true) {
            return Ok(reply_json(reply));
        }
        let sha = reply.pointer("/result/sha256").and_then(Value::as_str).unwrap_or("");
        let size = reply.pointer("/result/sizeBytes").and_then(Value::as_i64).unwrap_or(data.len() as i64).to_string();
        let ct = reply.pointer("/result/contentType").and_then(Value::as_str).unwrap_or("application/octet-stream");
        return Ok(encode_frame(&json!({
            "status": 200,
            "headers": [["content-type", ct], ["x-file-sha256", sha], ["x-file-size", size]]
        }), &data));
    }

    if method == "GET" && path == "/files-list" {
        let prefix = query_param(query, "prefix").unwrap_or_default();
        let (reply, _) = call_host(encode_frame(&json!({"op": "list", "bucket": "files", "prefix": prefix}), &[]), ts_files);
        return Ok(reply_json(reply));
    }

    if method == "POST" && path == "/call" {
        let Ok(payload) = serde_json::from_slice::<Value>(body) else {
            return Ok(write_json(400, json!({"error": "invalid_json"})));
        };
        let (reply, _) = call_host(
            encode_frame(&json!({
                "op": "call",
                "app": payload.get("app").cloned().unwrap_or(json!("")),
                "export": payload.get("export").cloned().unwrap_or(json!("handle_tool")),
                "payload": payload.get("payload").cloned().unwrap_or(Value::Null)
            }), &[]),
            ts_app_call,
        );
        return Ok(reply_json(reply));
    }

    if method == "GET" && path == "/session" {
        let (reply, _) = call_host(encode_frame(&json!({"op": "session"}), &[]), ts_auth);
        return Ok(reply_json(reply));
    }

    if method == "GET" && path == "/log" {
        let (reply, _) = call_host(encode_frame(&json!({"op": "write", "level": "info", "message": "garage-vertical"}), &[]), ts_log);
        return Ok(reply_json(reply));
    }

    Ok(write_json(404, json!({"error": "not_found", "path": path, "method": method})))
}
