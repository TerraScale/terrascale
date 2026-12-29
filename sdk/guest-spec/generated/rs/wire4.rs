use serde::{Deserialize, Serialize};

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportHandleToolInputCaller {
    #[serde(rename = "app")] pub app: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportHandleToolInputUserValue {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "email", skip_serializing_if = "Option::is_none")] pub email: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportHandleToolInputTenantValue {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "externalId")] pub external_id: String,
    #[serde(rename = "slug", skip_serializing_if = "Option::is_none")] pub slug: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportHandleToolInputInstance {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "calls", skip_serializing_if = "Option::is_none")] pub calls: Option<i64>,
    #[serde(rename = "startedAt", skip_serializing_if = "Option::is_none")] pub started_at: Option<String>,
    #[serde(rename = "key", skip_serializing_if = "Option::is_none")] pub key: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportHandleToolInput {
    #[serde(rename = "payload")] pub payload: serde_json::Value,
    #[serde(rename = "caller")] pub caller: ExportHandleToolInputCaller,
    #[serde(rename = "user", skip_serializing_if = "Option::is_none")] pub user: Option<ExportHandleToolInputUserValue>,
    #[serde(rename = "tenant", skip_serializing_if = "Option::is_none")] pub tenant: Option<ExportHandleToolInputTenantValue>,
    #[serde(rename = "instance", skip_serializing_if = "Option::is_none")] pub instance: Option<ExportHandleToolInputInstance>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExportHandleToolOutput {
    #[serde(rename = "result")] pub result: serde_json::Value,
}
