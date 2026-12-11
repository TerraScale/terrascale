use reqwest::Method;
use serde::{Deserialize, Serialize};

use crate::error::SdkResult;
use crate::models::ItemsEnvelope;
use crate::path::path_of;
use crate::transport::{Call, RequestOptions, Transport};

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FeatureOverride {
    pub tenant_id: String,
    pub enabled: bool,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct FeatureGate {
    pub key: String,
    pub enabled: bool,
    pub overrides: Vec<FeatureOverride>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum FeatureSource {
    Tenant,
    Default,
    Missing,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct FeatureEvaluation {
    pub key: String,
    pub enabled: bool,
    pub source: FeatureSource,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct SetFeature<'a> {
    enabled: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    tenant_id: Option<&'a str>,
}

#[derive(Debug, Clone)]
pub struct FeatureGates {
    transport: Transport,
    project_id: String,
}

impl FeatureGates {
    pub(crate) fn new(transport: Transport, project_id: &str) -> Self {
        Self { transport, project_id: project_id.to_owned() }
    }

    fn path(&self, key: &str) -> SdkResult<String> {
        path_of(&["projects", &self.project_id, "auth", "features", key])
    }

    pub async fn list(&self, options: Option<&RequestOptions>) -> SdkResult<Vec<FeatureGate>> {
        let path = path_of(&["projects", &self.project_id, "auth", "features"])?;
        let envelope: ItemsEnvelope<FeatureGate> = self.transport.json(Call::get(path, options)).await?;
        Ok(envelope.items)
    }

    pub async fn evaluate(&self, key: &str, tenant_id: Option<&str>, options: Option<&RequestOptions>) -> SdkResult<FeatureEvaluation> {
        let call = Call::get(self.path(key)?, options).query("tenantId", tenant_id.map(str::to_owned));
        self.transport.json(call).await
    }

    pub async fn set_default(&self, key: &str, enabled: bool, options: Option<&RequestOptions>) -> SdkResult<()> {
        self.set(key, SetFeature { enabled, tenant_id: None }, options).await
    }

    pub async fn set_override(&self, key: &str, tenant_id: &str, enabled: bool, options: Option<&RequestOptions>) -> SdkResult<()> {
        self.set(key, SetFeature { enabled, tenant_id: Some(tenant_id) }, options).await
    }

    async fn set(&self, key: &str, body: SetFeature<'_>, options: Option<&RequestOptions>) -> SdkResult<()> {
        let call = Call::new(Method::PUT, self.path(key)?, options).idempotent(true).json(&body)?;
        self.transport.no_content(call).await
    }

    pub async fn remove_override(&self, key: &str, tenant_id: &str, options: Option<&RequestOptions>) -> SdkResult<()> {
        let call = Call::delete(self.path(key)?, options).query("tenantId", Some(tenant_id.to_owned()));
        self.transport.no_content(call).await
    }

    pub async fn delete(&self, key: &str, options: Option<&RequestOptions>) -> SdkResult<()> {
        self.transport.no_content(Call::delete(self.path(key)?, options)).await
    }
}
