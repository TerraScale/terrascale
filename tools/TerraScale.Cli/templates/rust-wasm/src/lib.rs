use serde::Deserialize;
use serde_json::{Value, json};
use std::collections::BTreeMap;

wit_bindgen::generate!();

struct App;

#[derive(Deserialize)]
struct Request {
    method: String,
    path: String,
    #[serde(default)]
    action: String,
    #[serde(default)]
    state: BTreeMap<String, String>,
}

impl Guest for App {
    fn handle(request: String) -> String {
        match serde_json::from_str(&request) {
            Ok(input) => respond(input),
            Err(_) => json!({"status": 400, "body": "Invalid request"}),
        }
        .to_string()
    }
}

fn respond(mut request: Request) -> Value {
    const LIMIT: u32 = 1_000_000;
    let mut count = request
        .state
        .get("count")
        .and_then(|value| value.parse::<u32>().ok())
        .unwrap_or(0)
        .min(LIMIT);

    if matches!(request.method.as_str(), "GET" | "HEAD") && request.path == "/api/results" {
        return json!({
            "status": 200,
            "format": "json",
            "body": json!({"count": count}).to_string()
        });
    }
    if request.path != "/" {
        return json!({"status": 404, "body": "Not found"});
    }

    let increment = request.method == "POST" && request.action == "increment" && count < LIMIT;
    if increment {
        count += 1;
    }
    let mut reply = json!({
        "status": 200,
        "page": {
            "title": "Shared counter",
            "brand": "Rust on TerraScale",
            "description": "Open this page in another tab to see the count update live.",
            "live": true,
            "children": [
                {"kind": "metric", "text": "Total", "value": count.to_string()},
                {"kind": "row", "children": [
                    {"kind": "button", "text": "Add one", "action": "increment",
                     "tone": "primary", "disabled": count == LIMIT},
                    {"kind": "link", "text": "Results (JSON)", "value": "/api/results"}
                ]}
            ]
        }
    });
    if increment {
        request.state.insert("count".into(), count.to_string());
        reply["state"] = json!(request.state);
    }
    reply
}

export!(App);
