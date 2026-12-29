use serde_json::{json, Value};
use terrascale_app::{host::call_frame, HostFn, Response, Result};

pub fn probe() -> Result<Response> {
    let operations: Vec<Value> =
        serde_json::from_str(include_str!("../../../../guest-spec/host.json"))?;
    let mut results = Vec::new();
    let mut job = Value::Null;
    let mut messages = Vec::new();
    for operation in operations {
        let op = &operation["op"];
        let module = match operation["module"].as_str() {
            Some("ts_db") => HostFn::Db,
            Some("ts_files") => HostFn::Files,
            Some("ts_queues") => HostFn::Queues,
            Some("ts_jobs") => HostFn::Jobs,
            Some("ts_auth") => HostFn::Auth,
            Some("ts_secrets") => HostFn::Secrets,
            Some("ts_http_fetch") => HostFn::HttpFetch,
            Some("ts_crypto") => HostFn::Crypto,
            Some("ts_realtime") => HostFn::Realtime,
            Some("ts_log") => HostFn::Log,
            Some("ts_app_call") => HostFn::AppCall,
            Some("ts_telemetry") => HostFn::Telemetry,
            _ => return Ok(Response::text(500, "unknown module")),
        };
        let mut input = operation["example"].clone();
        input["op"] = op.clone();
        if module == HostFn::Jobs && op != "schedule" {
            input["id"] = job.clone();
        }
        if module == HostFn::Queues && op == "send" {
            for _ in 0..3 {
                call_frame::<_, Value>(module, &input, &[])?;
            }
        }
        if module == HostFn::Queues && op != "send" && op != "receive" {
            if let Some(message) = messages.pop() {
                let message: Value = message;
                input["id"] = message["id"].clone();
                input["lease"] = message["lease"].clone();
            }
        }
        let body = if op == "signXml" {
            br#"<root><note Id="note">hello</note></root>"#.as_slice()
        } else if operation["input"]["x-body"] == "bytes" {
            b"abc".as_slice()
        } else {
            &[]
        };
        let outcome = match call_frame::<_, Value>(module, &input, body) {
            Ok((result, bytes)) => {
                let mut result = result.unwrap_or(Value::Null);
                if module == HostFn::Secrets && result["value"].is_string() {
                    result["value"] = json!("[redacted]");
                }
                if module == HostFn::Jobs && op == "schedule" {
                    job = result["id"].clone();
                }
                if module == HostFn::Queues && op == "receive" {
                    messages = result["messages"].as_array().cloned().unwrap_or_default();
                }
                json!({"result":result,"bytes":bytes.len()})
            }
            Err(error) => json!({"code":error.code()}),
        };
        results.push(json!([module.as_str(), op, outcome]));
    }
    Response::json(200, &results)
}
