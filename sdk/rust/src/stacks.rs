use serde::{Deserialize, Deserializer, Serialize};
use std::collections::BTreeMap;

use crate::error::SdkResult;
use crate::models::DeletedResponse;
use crate::path::path_of;
use crate::redact::redacted_debug;
use crate::transport::{Call, RequestOptions, Transport};

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct StackSpec {
    pub name: String,
    pub regions: Vec<String>,
    pub services: Vec<StackService>,
    #[serde(default = "default_replicas")]
    pub replicas: u32,
}

fn default_replicas() -> u32 {
    1
}

impl StackSpec {
    pub fn new(name: impl Into<String>, regions: impl IntoIterator<Item = impl Into<String>>, services: Vec<StackService>) -> Self {
        Self {
            name: name.into(),
            regions: regions.into_iter().map(Into::into).collect(),
            services,
            replicas: default_replicas(),
        }
    }
}

#[derive(Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct StackService {
    pub name: String,
    pub image: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub port: Option<u16>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub ready_path: Option<String>,
    #[serde(default, deserialize_with = "null_as_default", skip_serializing_if = "Vec::is_empty")]
    pub command: Vec<String>,
    #[serde(default, deserialize_with = "null_as_default", skip_serializing_if = "BTreeMap::is_empty")]
    pub environment: BTreeMap<String, String>,
    #[serde(default, deserialize_with = "null_as_default", skip_serializing_if = "BTreeMap::is_empty")]
    pub secrets: BTreeMap<String, String>,
    #[serde(default, deserialize_with = "null_as_default", skip_serializing_if = "Vec::is_empty")]
    pub depends_on: Vec<String>,
    #[serde(default, deserialize_with = "null_as_default", skip_serializing_if = "Vec::is_empty")]
    pub volumes: Vec<String>,
    #[serde(default = "default_cpu")]
    pub cpu_milli: u32,
    #[serde(default = "default_memory", rename = "memoryMiB")]
    pub memory_mib: u32,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub user: Option<String>,
}

fn default_cpu() -> u32 {
    250
}

fn default_memory() -> u32 {
    256
}

fn null_as_default<'de, D, T>(deserializer: D) -> Result<T, D::Error>
where
    D: Deserializer<'de>,
    T: Default + Deserialize<'de>,
{
    Ok(Option::<T>::deserialize(deserializer)?.unwrap_or_default())
}

impl StackService {
    pub fn new(name: impl Into<String>, image: impl Into<String>) -> Self {
        Self {
            name: name.into(),
            image: image.into(),
            port: None,
            ready_path: None,
            command: Vec::new(),
            environment: BTreeMap::new(),
            secrets: BTreeMap::new(),
            depends_on: Vec::new(),
            volumes: Vec::new(),
            cpu_milli: default_cpu(),
            memory_mib: default_memory(),
            user: None,
        }
    }

    pub fn http(mut self, port: u16, ready_path: impl Into<String>) -> Self {
        self.port = Some(port);
        self.ready_path = Some(ready_path.into());
        self
    }
}

redacted_debug!(StackService { name, image, port, ready_path, depends_on, volumes, cpu_milli, memory_mib, user } secret { command, environment, secrets });

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DeployStackRequest {
    pub spec: StackSpec,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub expected_version: Option<String>,
    #[serde(default)]
    pub create_only: bool,
}

impl DeployStackRequest {
    pub fn new(spec: StackSpec) -> Self {
        Self { spec, expected_version: None, create_only: false }
    }
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RollbackStackRequest {
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub version: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub expected_version: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct StackRegion {
    pub region: String,
    pub desired: u32,
    pub ready: u32,
    pub status: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct StackRelease {
    pub version: String,
    pub created_at: String,
    pub services: Vec<String>,
    pub replicas: u32,
    pub stateful: bool,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct StackUsage {
    pub cpu_milli: u32,
    #[serde(rename = "memoryMiB")]
    pub memory_mib: u32,
    pub cpu_milli_seconds: u64,
    #[serde(rename = "memoryMiBSeconds")]
    pub memory_mib_seconds: u64,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct StackInfo {
    pub project_id: String,
    pub name: String,
    pub url: String,
    pub version: String,
    pub status: String,
    pub updated_at: String,
    pub regions: Vec<StackRegion>,
    pub releases: Vec<StackRelease>,
    pub usage: StackUsage,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub active_version: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub error: Option<String>,
    #[serde(default, deserialize_with = "null_as_default", skip_serializing_if = "Vec::is_empty")]
    pub aliases: Vec<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct StackList {
    pub items: Vec<StackInfo>,
}

#[derive(Debug, Clone)]
pub struct Stacks {
    transport: Transport,
    project_id: String,
}

impl Stacks {
    pub(crate) fn new(transport: Transport, project_id: String) -> Self {
        Self { transport, project_id }
    }

    pub async fn list(&self, options: Option<&RequestOptions>) -> SdkResult<StackList> {
        let path = path_of(&["projects", &self.project_id, "stacks"])?;
        self.transport.json(Call::get(path, options)).await
    }

    pub async fn get(&self, name: &str, options: Option<&RequestOptions>) -> SdkResult<StackInfo> {
        let path = path_of(&["projects", &self.project_id, "stacks", name])?;
        self.transport.json(Call::get(path, options)).await
    }

    pub async fn deploy(&self, input: &DeployStackRequest, options: Option<&RequestOptions>) -> SdkResult<StackInfo> {
        let path = path_of(&["projects", &self.project_id, "stacks", &input.spec.name, "deploy"])?;
        self.transport.json(Call::post(path, options).long_running().json(input)?).await
    }

    pub async fn rollback(&self, name: &str, input: &RollbackStackRequest, options: Option<&RequestOptions>) -> SdkResult<StackInfo> {
        let path = path_of(&["projects", &self.project_id, "stacks", name, "rollback"])?;
        self.transport.json(Call::post(path, options).long_running().json(input)?).await
    }

    pub async fn delete(&self, name: &str, options: Option<&RequestOptions>) -> SdkResult<DeletedResponse> {
        let path = path_of(&["projects", &self.project_id, "stacks", name])?;
        self.transport.json(Call::delete(path, options)).await
    }
}
