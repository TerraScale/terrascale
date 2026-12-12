use serde::{Deserialize, Serialize, Serializer};

use crate::error::{SdkError, SdkResult};
use crate::models::DeletedResponse;
use crate::path::path_of;
use crate::redact::redacted_debug;
use crate::transport::{Call, RequestOptions, Transport};

pub const APP_REGION_HEADER: &str = "x-app-region";
pub const APP_PRIMARY_REGION_HEADER: &str = "x-app-primary-region";
pub const MAX_APP_PACKAGE_BYTES: usize = 1024 * 1024;
pub const MAX_APP_COMPONENT_BYTES: usize = 4 * MAX_APP_PACKAGE_BYTES;

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AppDatabase {
    pub name: String,
    pub id: String,
    pub read_only: bool,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AppPlacement {
    pub regions: Vec<String>,
    pub primary_region: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AppRelease {
    pub version: String,
    pub created_at: String,
    pub bytes: u32,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub database: Option<AppDatabase>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub placement: Option<AppPlacement>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HostedAppInfo {
    pub project_id: String,
    pub name: String,
    pub url: String,
    pub version: String,
    pub updated_at: String,
    pub releases: Vec<AppRelease>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct HostedAppList {
    pub items: Vec<HostedAppInfo>,
}

#[derive(Clone, Default, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct DeployAppRequest {
    #[serde(serialize_with = "serialize_component")]
    pub component: Vec<u8>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub expected_version: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub database: Option<String>,
    pub read_only: bool,
    pub create_only: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub placement: Option<AppPlacement>,
}

impl DeployAppRequest {
    pub const MAX_PACKAGE_BYTES: usize = MAX_APP_PACKAGE_BYTES;
    pub const MAX_COMPONENT_BYTES: usize = MAX_APP_COMPONENT_BYTES;

    pub fn new(component: impl Into<Vec<u8>>) -> Self {
        Self { component: component.into(), ..Self::default() }
    }
}

fn serialize_component<S: Serializer>(component: &[u8], serializer: S) -> Result<S::Ok, S::Error> {
    serializer.serialize_str(&crate::base64::standard(component))
}

redacted_debug!(DeployAppRequest { expected_version, database, read_only, create_only, placement } secret { component });

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RollbackAppRequest {
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub version: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub expected_version: Option<String>,
}

#[derive(Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct InvokeAppRequest {
    pub path: String,
    pub body: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub expected_version: Option<String>,
}

redacted_debug!(InvokeAppRequest { path, expected_version } secret { body });

#[derive(Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct InvokeAppResponse {
    pub status: u16,
    pub body: String,
    pub format: String,
    pub version: String,
}

redacted_debug!(InvokeAppResponse { status, format, version } secret { body });

#[derive(Deserialize)]
struct DeletedApp {
    id: String,
}

#[derive(Debug, Clone)]
pub struct Apps {
    transport: Transport,
    project_id: String,
}

impl Apps {
    pub(crate) fn new(transport: Transport, project_id: String) -> Self {
        Self { transport, project_id }
    }

    pub async fn list(&self, options: Option<&RequestOptions>) -> SdkResult<HostedAppList> {
        let path = path_of(&["projects", &self.project_id, "apps"])?;
        self.transport.json(Call::get(path, options)).await
    }

    pub async fn get(&self, app: &str, options: Option<&RequestOptions>) -> SdkResult<HostedAppInfo> {
        let path = path_of(&["projects", &self.project_id, "apps", app])?;
        self.transport.json(Call::get(path, options)).await
    }

    pub async fn deploy(&self, app: &str, input: &DeployAppRequest, options: Option<&RequestOptions>) -> SdkResult<HostedAppInfo> {
        let path = path_of(&["projects", &self.project_id, "apps", app, "deploy"])?;
        if input.component.is_empty() || input.component.len() > MAX_APP_PACKAGE_BYTES {
            return Err(SdkError::validation_error("Supply a WebAssembly component or gzip package of 1 byte to 1 MiB."));
        }
        self.transport.json(Call::post(path, options).long_running().json(input)?).await
    }

    pub async fn invoke(&self, app: &str, input: &InvokeAppRequest, options: Option<&RequestOptions>) -> SdkResult<InvokeAppResponse> {
        let path = path_of(&["projects", &self.project_id, "apps", app, "invoke"])?;
        self.transport.json(Call::post(path, options).json(input)?).await
    }

    pub async fn rollback(&self, app: &str, input: &RollbackAppRequest, options: Option<&RequestOptions>) -> SdkResult<HostedAppInfo> {
        let path = path_of(&["projects", &self.project_id, "apps", app, "rollback"])?;
        self.transport.json(Call::post(path, options).long_running().json(input)?).await
    }

    pub async fn delete(&self, app: &str, options: Option<&RequestOptions>) -> SdkResult<DeletedResponse> {
        let path = path_of(&["projects", &self.project_id, "apps", app])?;
        let deleted: DeletedApp = self.transport.json(Call::delete(path, options)).await?;
        Ok(DeletedResponse { id: deleted.id, deleted: true })
    }
}
