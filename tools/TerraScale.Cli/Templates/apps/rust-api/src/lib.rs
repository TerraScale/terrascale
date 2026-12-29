use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use terrascale_app::clients::db::QueryRequest;
use terrascale_app::clients::{db_main, log, UpdateOptions};
use terrascale_app::error::{Error, Result};
use terrascale_app::router::Router;
use terrascale_app::types::{Request, Response};
use terrascale_app::export_handle;

const COLLECTION: &str = "items";
const MAX_BODY_BYTES: usize = 65_536;

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct ItemRecord {
    name: String,
    #[serde(default)]
    description: String,
    status: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    created_by: Option<String>,
}

#[derive(Debug, Deserialize)]
struct CreateItem {
    name: String,
    #[serde(default)]
    description: String,
    #[serde(default)]
    status: Option<String>,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct UpdateItem {
    #[serde(default)]
    name: Option<String>,
    #[serde(default)]
    description: Option<String>,
    #[serde(default)]
    status: Option<String>,
    #[serde(default)]
    expected_updated_at: Option<String>,
}

fn is_valid_id(id: &str) -> bool {
    !id.is_empty()
        && id.len() <= 128
        && id
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || b == b'-' || b == b'_')
}

fn is_valid_status(status: &str) -> bool {
    matches!(status, "active" | "draft" | "archived")
}

fn api_error(status: u16, code: &str, message: &str) -> Result<Response> {
    Response::json(status, &json!({ "error": { "code": code, "message": message } }))
}

fn map_sdk_error(err: &Error) -> Result<Response> {
    let status = match err.code() {
        "invalid_request" => 400,
        "forbidden" => 403,
        "not_found" => 404,
        "conflict" | "precondition_failed" => 409,
        "limit_exceeded" | "quota_exceeded" => 429,
        "timeout" => 504,
        _ => 503,
    };
    api_error(status, err.code(), err.message())
}

fn app_label(req: &Request) -> &str {
    if req.app.is_empty() {
        "{{APP_NAME}}"
    } else {
        req.app.as_str()
    }
}

fn handle_request(req: Request) -> Result<Response> {
    let router = Router::new()
        .layer(|req, next| {
            let resp = next.run(req)?
                .header("cache-control", "no-store")
                .header("x-content-type-options", "nosniff")
                .header("referrer-policy", "no-referrer");
            Ok(resp)
        })
        .get("/health", |req| {
            Response::json(200, &json!({ "ok": true, "service": app_label(&req) }))
        })
        .get("/", |req| {
            Response::json(
                200,
                &json!({
                    "service": app_label(&req),
                    "runtime": "rust-wasm",
                    "routes": [
                        "GET /health",
                        "GET /api/items",
                        "GET /api/items/:id",
                        "POST /api/items",
                        "PATCH /api/items/:id",
                        "DELETE /api/items/:id"
                    ]
                }),
            )
        })
        .get("/api/items", |req| {
            let limit = req
                .query_param("limit")
                .and_then(|v| v.parse::<u32>().ok())
                .map(|n| n.clamp(1, 100))
                .unwrap_or(25);
            let mut q = QueryRequest::new().limit(limit).total(true);
            if let Some(cursor) = req.query_param("cursor") {
                if !cursor.is_empty() {
                    q = q.cursor(cursor);
                }
            }
            match db_main().collection::<ItemRecord>(COLLECTION).query(&q) {
                Ok(page) => Response::json(
                    200,
                    &json!({
                        "items": page.items,
                        "nextCursor": page.next_cursor,
                        "total": page.total
                    }),
                ),
                Err(err) => map_sdk_error(&err),
            }
        })
        .get("/api/items/:id", |req| {
            let id = req.param("id").unwrap_or_default().to_owned();
            if !is_valid_id(&id) {
                return api_error(400, "invalid_id", "Item id contains invalid characters.");
            }
            match db_main().collection::<ItemRecord>(COLLECTION).get(&id) {
                Ok(Some(doc)) => Response::json(200, &doc),
                Ok(None) => api_error(404, "not_found", "Item not found."),
                Err(err) => map_sdk_error(&err),
            }
        })
        .post("/api/items", |req| {
            if req.body.len() > MAX_BODY_BYTES {
                return api_error(413, "payload_too_large", "Request body exceeds 64 KiB.");
            }
            if let Some(ct) = req.header("content-type") {
                if !ct.to_ascii_lowercase().starts_with("application/json") {
                    return api_error(415, "unsupported_media_type", "Send application/json.");
                }
            }
            let payload: CreateItem = match serde_json::from_slice(&req.body) {
                Ok(p) => p,
                Err(_) => return api_error(400, "invalid_json", "Request body must be valid JSON."),
            };
            let name = payload.name.trim();
            if name.is_empty() || name.len() > 120 {
                return api_error(400, "invalid_name", "name must be 1 to 120 characters.");
            }
            let description = payload.description.trim();
            if description.len() > 1000 {
                return api_error(400, "invalid_description", "description must be 1000 characters or fewer.");
            }
            let status = payload.status.as_deref().unwrap_or("active");
            if !is_valid_status(status) {
                return api_error(400, "invalid_status", "status must be active, draft or archived.");
            }
            let record = ItemRecord {
                name: name.to_owned(),
                description: description.to_owned(),
                status: status.to_owned(),
                created_by: req.user.as_ref().map(|u| u.id.clone()),
            };
            match db_main().collection::<ItemRecord>(COLLECTION).insert(&record) {
                Ok(saved) => {
                    let _ = log().info("item created");
                    Response::json(201, &saved)
                }
                Err(err) => map_sdk_error(&err),
            }
        })
        .patch("/api/items/:id", |req| {
            let id = req.param("id").unwrap_or_default().to_owned();
            if !is_valid_id(&id) {
                return api_error(400, "invalid_id", "Item id contains invalid characters.");
            }
            if req.body.len() > MAX_BODY_BYTES {
                return api_error(413, "payload_too_large", "Request body exceeds 64 KiB.");
            }
            if let Some(ct) = req.header("content-type") {
                if !ct.to_ascii_lowercase().starts_with("application/json") {
                    return api_error(415, "unsupported_media_type", "Send application/json.");
                }
            }
            let payload: UpdateItem = match serde_json::from_slice(&req.body) {
                Ok(p) => p,
                Err(_) => return api_error(400, "invalid_json", "Request body must be valid JSON."),
            };
            let col = db_main().collection::<ItemRecord>(COLLECTION);
            let existing = match col.get(&id) {
                Ok(Some(doc)) => doc,
                Ok(None) => return api_error(404, "not_found", "Item not found."),
                Err(err) => return map_sdk_error(&err),
            };
            let mut data = existing.data;
            if let Some(name) = payload.name {
                let trimmed = name.trim();
                if trimmed.is_empty() || trimmed.len() > 120 {
                    return api_error(400, "invalid_name", "name must be 1 to 120 characters.");
                }
                data.name = trimmed.to_owned();
            }
            if let Some(description) = payload.description {
                let trimmed = description.trim();
                if trimmed.len() > 1000 {
                    return api_error(400, "invalid_description", "description must be 1000 characters or fewer.");
                }
                data.description = trimmed.to_owned();
            }
            if let Some(status) = payload.status {
                if !is_valid_status(&status) {
                    return api_error(400, "invalid_status", "status must be active, draft or archived.");
                }
                data.status = status;
            }
            let opts = payload
                .expected_updated_at
                .map(|ts| UpdateOptions::new().expected_updated_at(ts))
                .unwrap_or_default();
            match col.update_with(&id, &data, &opts) {
                Ok(saved) => Response::json(200, &saved),
                Err(err) => map_sdk_error(&err),
            }
        })
        .delete("/api/items/:id", |req| {
            let id = req.param("id").unwrap_or_default().to_owned();
            if !is_valid_id(&id) {
                return api_error(400, "invalid_id", "Item id contains invalid characters.");
            }
            match db_main().collection::<Value>(COLLECTION).delete(&id) {
                Ok(result) => {
                    let _ = log().info("item deleted");
                    Response::json(200, &json!({ "deleted": result.deleted }))
                }
                Err(err) => map_sdk_error(&err),
            }
        });

    router.dispatch(req)
}

export_handle!(handle_request);
