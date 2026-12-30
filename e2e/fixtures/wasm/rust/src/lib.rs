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
    fn ts_secrets(ptr: *const u8, len: usize) -> usize;
    fn ts_http_fetch(ptr: *const u8, len: usize) -> usize;
    fn ts_crypto(ptr: *const u8, len: usize) -> usize;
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
    let version = meta.get("version").and_then(Value::as_str).unwrap_or("");

    if method == "GET" && (path == "/" || path == "/health") {
        return Ok(write_json(200, json!({
            "app": "rust",
            "version": version,
            "mount": meta.get("mount").cloned().unwrap_or(json!("")),
            "path": path,
            "query": query,
            "host": meta.get("host").cloned().unwrap_or(json!("")),
            "tenant": meta.get("tenant").cloned().unwrap_or(Value::Null),
            "user": meta.get("user").cloned().unwrap_or(Value::Null)
        })));
    }

    if method == "POST" && path == "/db" {
        let Ok(payload) = serde_json::from_slice::<Value>(body) else {
            return Ok(write_json(400, json!({"error": "invalid_json"})));
        };
        let mut req = json!({
            "op": "insert",
            "database": payload.get("database").and_then(Value::as_str).unwrap_or("main"),
            "collection": payload.get("collection").cloned().unwrap_or(json!("notes")),
            "data": payload.get("data").cloned().unwrap_or(json!({}))
        });
        if let Some(id) = payload.get("id").and_then(Value::as_str) {
            req["id"] = json!(id);
        }
        let (reply, _) = call_host(encode_frame(&req, &[]), ts_db);
        return Ok(reply_json(reply));
    }

    if method == "GET" && path == "/db" {
        let database = query_param(query, "database").unwrap_or_else(|| "main".to_string());
        let collection = query_param(query, "collection").unwrap_or_else(|| "notes".to_string());
        let req = match query_param(query, "id") {
            Some(id) => json!({"op": "get", "database": database, "collection": collection, "id": id}),
            None => json!({"op": "query", "database": database, "collection": collection, "limit": 50}),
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

    if method == "GET" && path == "/secrets" {
        let name = query_param(query, "name").unwrap_or_default();
        let (reply, _) = call_host(encode_frame(&json!({"op": "get", "name": name}), &[]), ts_secrets);
        return Ok(reply_json(reply));
    }

    if method == "POST" && path == "/crypto/sign-xml" {
        let cert = query_param(query, "cert").unwrap_or_default();
        let reference = query_param(query, "ref").unwrap_or_default();
        let alg = query_param(query, "alg").unwrap_or_else(|| "rsa-sha256".to_string());
        let (reply, signed) = call_host(encode_frame(&json!({"op": "signXml", "certificate": cert, "referenceId": reference, "algorithm": alg}), body), ts_crypto);
        if reply.get("ok").and_then(Value::as_bool) != Some(true) {
            return Ok(reply_json(reply));
        }
        let not_after = reply.pointer("/result/certificateNotAfter").and_then(Value::as_str).unwrap_or("");
        return Ok(encode_frame(&json!({
            "status": 200,
            "headers": [["content-type", "application/xml"], ["x-cert-not-after", not_after]]
        }), &signed));
    }

    if method == "POST" && path == "/fetch" {
        let Ok(payload) = serde_json::from_slice::<Value>(body) else {
            return Ok(write_json(400, json!({"error": "invalid_json"})));
        };
        let mut req = json!({"op": "fetch", "url": payload.get("url").cloned().unwrap_or(json!(""))});
        if let Some(m) = payload.get("method") {
            req["method"] = m.clone();
        }
        if let Some(c) = payload.get("clientCertificate") {
            req["clientCertificate"] = c.clone();
        }
        if let Some(h) = payload.get("headers") {
            req["headers"] = h.clone();
        }
        if let Some(sh) = payload.get("secretHeaders") {
            req["secretHeaders"] = sh.clone();
        }
        let req_body = payload.get("body").and_then(Value::as_str).unwrap_or("").as_bytes();
        let (reply, resp_body) = call_host(encode_frame(&req, req_body), ts_http_fetch);
        if reply.get("ok").and_then(Value::as_bool) != Some(true) {
            return Ok(write_json(error_status(&reply), json!({"ok": false, "error": reply.get("error").cloned().unwrap_or(Value::Null)})));
        }
        let status = reply.pointer("/result/status").and_then(Value::as_u64).unwrap_or(0);
        let headers = reply.pointer("/result/headers").cloned().unwrap_or(json!([]));
        return Ok(write_json(200, json!({
            "ok": true,
            "status": status,
            "headers": headers,
            "body": String::from_utf8_lossy(&resp_body)
        })));
    }

    Ok(write_json(404, json!({"error": "not_found", "path": path, "method": method})))
}
