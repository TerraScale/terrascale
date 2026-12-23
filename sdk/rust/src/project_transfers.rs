use serde::{Deserialize, Serialize};
use serde_json::json;

use crate::error::SdkResult;
use crate::models_account::{ApiKeyInfo, ProjectInviteInfo, ProjectMemberInfo};
use crate::path::path_of;
use crate::transport::{Call, RequestOptions, Transport};

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct ProjectTransferInfo {
    pub id: String,
    pub project_id: String,
    pub project_name: String,
    pub kind: String,
    pub state: String,
    pub direction: String,
    pub from_name: String,
    pub to_email: String,
    pub previous_owner_role: String,
    pub note: Option<String>,
    pub personal: bool,
    pub created_at: String,
    pub expires_at: String,
    pub accepted_at: Option<String>,
    pub switch_at: Option<String>,
    pub switched_at: Option<String>,
    pub ended_at: Option<String>,
    pub hold_hours: i32,
    pub reschedules: i32,
    pub reschedule_reason: Option<String>,
    pub new_name: Option<String>,
    pub fence_start: Option<String>,
    pub lagging_regions: Vec<String>,
    pub caught_up_at: Option<String>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct ProjectTransferList {
    pub incoming: Vec<ProjectTransferInfo>,
    pub outgoing: Vec<ProjectTransferInfo>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct TransferBlocker {
    pub code: String,
    pub message: String,
    pub resource: Option<String>,
    pub limit: Option<i64>,
    pub used: Option<i64>,
    pub after: Option<i64>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct TransferWarning {
    pub code: String,
    pub message: String,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct TransferLimitRow {
    pub resource: String,
    pub label: String,
    pub now: i64,
    pub after: i64,
    pub limit: Option<i64>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct TransferFitReport {
    pub fits: bool,
    pub plan_slug: String,
    pub plan_name: String,
    pub monthly_price_cents: i64,
    pub currency: String,
    pub limits: Vec<TransferLimitRow>,
    pub blockers: Vec<TransferBlocker>,
    pub warnings: Vec<TransferWarning>,
    pub project_operations_last30_days: i64,
    pub expected_operations_rest_of_month: i64,
    pub ends_plan_override: bool,
    pub plan_override_slug: Option<String>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct TransferContents {
    pub databases: i32,
    pub tenants: i32,
    pub buckets: i32,
    pub apps: i32,
    pub custom_domains: i32,
    pub members: i32,
    pub pending_invites: i32,
    pub pending_invites_from_sender: i32,
    pub api_keys: i32,
    pub api_keys_from_sender: i32,
    pub webhooks: i32,
    pub webhook_hosts: i32,
    #[serde(rename = "oAuthClients")]
    pub oauth_clients: i32,
    pub sign_in_clients: i32,
    pub storage_bytes: i64,
    pub uses_containers: bool,
    pub uses_registry: bool,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct TransferDetails {
    pub members: Vec<ProjectMemberInfo>,
    pub invites: Vec<ProjectInviteInfo>,
    pub keys: Vec<ApiKeyInfo>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct ProjectTransferReview {
    pub transfer: ProjectTransferInfo,
    pub contents: TransferContents,
    pub fit: TransferFitReport,
    pub name_taken: bool,
    pub suggested_name: Option<String>,
    pub hold_hours: i32,
    pub details: Option<TransferDetails>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct ProjectTransferEnded {
    pub cancelled: bool,
    pub transfer_id: String,
    pub state: String,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct TransferBlockState {
    pub blocked: bool,
}

#[derive(Clone, Default, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct StartProjectTransferRequest {
    pub project_id: String,
    pub to_email: String,
    pub confirm_name: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub previous_owner_role: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub note: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub password: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub code: Option<String>,
}

#[derive(Clone, Default, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct AcceptProjectTransferRequest {
    pub confirm_name: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub previous_owner_role: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub new_name: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub password: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub code: Option<String>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct InheritedAccessItem {
    pub kind: String,
    pub id: String,
    pub name: String,
    pub detail: Option<String>,
    pub created_at: Option<String>,
    pub from_previous_owner: bool,
    pub decision: Option<String>,
    pub revoke_at: Option<String>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct InheritedAccessInfo {
    pub transfer_id: String,
    pub project_id: String,
    pub previous_owner: String,
    pub switched_at: Option<String>,
    pub items: Vec<InheritedAccessItem>,
    pub all_reviewed: bool,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ReviewInheritedAccessRequest {
    pub kind: String,
    pub id: String,
    pub decision: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub revoke_at: Option<String>,
}

#[derive(Debug, Clone)]
pub struct ProjectTransfers {
    transport: Transport,
}

const ROOT: &str = "ownership-transfers";

impl ProjectTransfers {
    pub(crate) fn new(transport: Transport) -> Self {
        Self { transport }
    }

    pub async fn start(&self, request: &StartProjectTransferRequest, options: Option<&RequestOptions>) -> SdkResult<ProjectTransferInfo> {
        self.transport.json(Call::post(path_of(&[ROOT])?, options).json(request)?).await
    }

    pub async fn list(&self, options: Option<&RequestOptions>) -> SdkResult<ProjectTransferList> {
        self.transport.json(Call::get(path_of(&[ROOT])?, options)).await
    }

    pub async fn get(&self, transfer_id: &str, options: Option<&RequestOptions>) -> SdkResult<ProjectTransferInfo> {
        self.transport.json(Call::get(path_of(&[ROOT, transfer_id])?, options)).await
    }

    pub async fn review(&self, transfer_id: &str, options: Option<&RequestOptions>) -> SdkResult<ProjectTransferReview> {
        self.transport.json(Call::get(path_of(&[ROOT, transfer_id, "review"])?, options)).await
    }

    pub async fn accept(&self, transfer_id: &str, request: &AcceptProjectTransferRequest, options: Option<&RequestOptions>) -> SdkResult<ProjectTransferInfo> {
        self.transport.json(Call::post(path_of(&[ROOT, transfer_id, "accept"])?, options).json(request)?).await
    }

    pub async fn decline(&self, transfer_id: &str, options: Option<&RequestOptions>) -> SdkResult<ProjectTransferEnded> {
        self.transport.json(Call::post(path_of(&[ROOT, transfer_id, "decline"])?, options)).await
    }

    pub async fn cancel(&self, transfer_id: &str, options: Option<&RequestOptions>) -> SdkResult<ProjectTransferEnded> {
        self.transport.json(Call::post(path_of(&[ROOT, transfer_id, "cancel"])?, options)).await
    }

    pub async fn cancel_by_link(&self, token: &str, options: Option<&RequestOptions>) -> SdkResult<ProjectTransferEnded> {
        self.transport.json(Call::post(path_of(&[ROOT, "cancel-link"])?, options).json(&json!({ "token": token }))?).await
    }

    pub async fn block_by_link(&self, token: &str, options: Option<&RequestOptions>) -> SdkResult<TransferBlockState> {
        self.transport.json(Call::post(path_of(&[ROOT, "block-link"])?, options).json(&json!({ "token": token }))?).await
    }

    pub async fn unblock(&self, options: Option<&RequestOptions>) -> SdkResult<TransferBlockState> {
        self.transport.json(Call::delete(path_of(&[ROOT, "block"])?, options)).await
    }

    pub async fn list_inherited_access(&self, transfer_id: &str, options: Option<&RequestOptions>) -> SdkResult<InheritedAccessInfo> {
        self.transport.json(Call::get(path_of(&[ROOT, transfer_id, "inherited-access"])?, options)).await
    }

    pub async fn review_inherited_access(&self, transfer_id: &str, request: &ReviewInheritedAccessRequest, options: Option<&RequestOptions>) -> SdkResult<InheritedAccessInfo> {
        self.transport.json(Call::post(path_of(&[ROOT, transfer_id, "inherited-access"])?, options).json(request)?).await
    }
}
