use serde::{Deserialize, Serialize};

use crate::pagination::CursorPage;

pub const MAX_RESOLVE_DATABASES: usize = 32;

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct PersonalDatabaseOptions {
    pub name: String,
    pub environment: String,
    pub service: String,
}

impl Default for PersonalDatabaseOptions {
    fn default() -> Self {
        Self {
            name: "main".to_owned(),
            environment: "production".to_owned(),
            service: "app".to_owned(),
        }
    }
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct ProvisioningIssue {
    pub id: String,
    pub tenant_id: String,
    pub display_name: String,
    pub state: String,
    pub reason: String,
    pub attempts: i32,
    pub next_attempt_at: String,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ProvisioningIssuePage {
    #[serde(default)]
    pub items: Vec<ProvisioningIssue>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub next_cursor: Option<String>,
}

impl CursorPage for ProvisioningIssuePage {
    fn next_cursor(&self) -> Option<&str> {
        self.next_cursor.as_deref()
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SchemaRolloutJobRequest {
    pub template: String,
    pub version: i32,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub environment: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub service: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub name: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub from_version: Option<i32>,
    #[serde(default = "preview_default")]
    pub preview: bool,
}

fn preview_default() -> bool {
    true
}

impl Default for SchemaRolloutJobRequest {
    fn default() -> Self {
        Self {
            template: String::new(),
            version: 0,
            environment: None,
            service: None,
            name: None,
            from_version: None,
            preview: true,
        }
    }
}

impl SchemaRolloutJobRequest {
    pub fn new(template: impl Into<String>, version: i32) -> Self {
        Self {
            template: template.into(),
            version,
            ..Self::default()
        }
    }

    pub fn environment(mut self, environment: impl Into<String>) -> Self {
        self.environment = Some(environment.into());
        self
    }

    pub fn service(mut self, service: impl Into<String>) -> Self {
        self.service = Some(service.into());
        self
    }

    pub fn name_prefix(mut self, name: impl Into<String>) -> Self {
        self.name = Some(name.into());
        self
    }

    pub fn from_version(mut self, version: i32) -> Self {
        self.from_version = Some(version);
        self
    }

    pub fn preview(mut self, preview: bool) -> Self {
        self.preview = preview;
        self
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum SchemaRolloutJobAction {
    Pause,
    Resume,
    Retry,
}

impl SchemaRolloutJobAction {
    pub fn as_str(self) -> &'static str {
        match self {
            Self::Pause => "pause",
            Self::Resume => "resume",
            Self::Retry => "retry",
        }
    }
}

pub const SCHEMA_ROLLOUT_JOB_QUEUED: &str = "queued";
pub const SCHEMA_ROLLOUT_JOB_RUNNING: &str = "running";
pub const SCHEMA_ROLLOUT_JOB_PAUSED: &str = "paused";
pub const SCHEMA_ROLLOUT_JOB_COMPLETED: &str = "completed";
pub const SCHEMA_ROLLOUT_JOB_FAILED: &str = "failed";

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct SchemaRolloutJob {
    pub id: String,
    pub selector: SchemaRolloutJobRequest,
    pub state: String,
    pub processed: i64,
    pub applied: i64,
    pub pending: i64,
    pub blocked: i64,
    pub failed: i64,
    pub created_at: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub message: Option<String>,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SchemaRolloutJobPage {
    #[serde(default)]
    pub items: Vec<SchemaRolloutJob>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub next_cursor: Option<String>,
}

impl CursorPage for SchemaRolloutJobPage {
    fn next_cursor(&self) -> Option<&str> {
        self.next_cursor.as_deref()
    }
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DatabaseHandlesRequest {
    pub names: Vec<String>,
}
