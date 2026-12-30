use reqwest::Method;
use serde::de::DeserializeOwned;
use serde_json::{json, Map, Value};

use crate::database::Database;
use crate::enums::{ApiKeyScope, ProjectRole};
use crate::error::SdkResult;
use crate::models::{DatabaseConsistency, DatabaseDetails, DatabaseInfo, DeletedResponse, Page};
use crate::models_account::{
    AcceptedProjectInviteResponse, ApiKeyInfo, AuditLogEntry, CreatedApiKeyResponse, CreatedProjectInviteResponse, ProjectInfo, ProjectInvitePreview, ProjectMemberRoleResponse, ProjectMembersResponse, RemovedProjectMemberResponse,
};
use crate::models_keys::{ApiKeyTenants, CurrentKeyInfo, IssueTenantTokenRequest, KeyTenantReachResponse, TenantTokenResponse, UpdateApiKeyRequest};
use crate::pagination::PageOptions;
use crate::path::path_of;
use crate::project_transfers::ProjectTransfers;
use crate::realtime::{ChangeSubscription, SubscribeOptions};
use crate::tenancy::Tenancy;
use crate::transport::{Call, RequestOptions, Transport};

#[derive(Debug, Clone, Default)]
pub struct CreateApiKeyOptions {
    pub scopes: Option<Vec<ApiKeyScope>>,
    pub expires_at: Option<String>,
    pub tenants: Option<ApiKeyTenants>,
    pub project_databases: Option<bool>,
    pub request: RequestOptions,
}

#[derive(Debug, Clone, Default)]
pub struct CreateDatabaseOptions {
    pub regions: Option<Vec<String>>,
    pub consistency: Option<DatabaseConsistency>,
    pub request: RequestOptions,
}

#[derive(Debug, Clone, Default)]
pub struct ListAuditLogsOptions {
    pub limit: Option<u32>,
    pub cursor: Option<String>,
    pub action: Option<String>,
    pub request: RequestOptions,
}

#[derive(Debug, Clone, Default)]
pub struct RemoveMemberOptions {
    pub revoke_created: bool,
    pub request: RequestOptions,
}

#[derive(Debug, Clone)]
pub struct Projects {
    transport: Transport,
}

impl Projects {
    pub(crate) fn new(transport: Transport) -> Self {
        Self { transport }
    }

    pub(crate) fn transport_ref(&self) -> &Transport {
        &self.transport
    }

    pub fn transfers(&self) -> ProjectTransfers {
        ProjectTransfers::new(self.transport.clone())
    }

    pub fn tenancy(&self, project_id: &str) -> Tenancy {
        Tenancy::new(self.transport.clone(), project_id.to_owned())
    }

    pub fn db_for(&self, info: &DatabaseInfo) -> Database {
        Database::new(
            self.transport.clone(),
            Some(info.project_id.clone()),
            info.name.clone(),
        )
    }

    pub async fn list_page(&self, page: Option<&PageOptions>, options: Option<&RequestOptions>) -> SdkResult<Page<ProjectInfo>> {
        self.transport.page(Call::get(String::from("/projects"), options).page(page)).await
    }

    pub async fn list(&self, page: Option<&PageOptions>, options: Option<&RequestOptions>) -> SdkResult<Vec<ProjectInfo>> {
        Ok(self.list_page(page, options).await?.items)
    }

    pub async fn get(&self, project_id: &str, options: Option<&RequestOptions>) -> SdkResult<ProjectInfo> {
        self.transport.json(Call::get(path_of(&["projects", project_id])?, options)).await
    }

    pub async fn create(&self, name: &str, options: Option<&RequestOptions>) -> SdkResult<ProjectInfo> {
        self.transport.json(Call::post(String::from("/projects"), options).json(&json!({ "name": name }))?).await
    }

    pub async fn update(&self, project_id: &str, name: &str, options: Option<&RequestOptions>) -> SdkResult<ProjectInfo> {
        let call = Call::new(Method::PATCH, path_of(&["projects", project_id])?, options).json(&json!({ "name": name }))?;
        self.transport.json(call).await
    }

    pub async fn delete(&self, project_id: &str, options: Option<&RequestOptions>) -> SdkResult<DeletedResponse> {
        self.transport.json(Call::delete(path_of(&["projects", project_id])?, options)).await
    }

    pub fn subscribe<T: DeserializeOwned>(&self, project_id: &str, mut options: SubscribeOptions) -> SdkResult<ChangeSubscription<T>> {
        options.after_seq = None;
        options.last_event_id = None;
        ChangeSubscription::new(self.transport.clone(), path_of(&["projects", project_id, "events"])?, options, false)
    }

    pub async fn list_keys_page(&self, project_id: &str, page: Option<&PageOptions>, options: Option<&RequestOptions>) -> SdkResult<Page<ApiKeyInfo>> {
        self.transport.page(Call::get(path_of(&["projects", project_id, "keys"])?, options).page(page)).await
    }

    pub async fn list_keys(&self, project_id: &str, page: Option<&PageOptions>, options: Option<&RequestOptions>) -> SdkResult<Vec<ApiKeyInfo>> {
        Ok(self.list_keys_page(project_id, page, options).await?.items)
    }

    pub async fn create_key(&self, project_id: &str, name: &str, options: Option<&CreateApiKeyOptions>) -> SdkResult<CreatedApiKeyResponse> {
        let mut body = Map::new();
        body.insert(String::from("name"), Value::String(name.to_owned()));
        if let Some(scopes) = options.and_then(|o| o.scopes.as_ref()) {
            body.insert(String::from("scopes"), json!(scopes));
        }
        if let Some(expires) = options.and_then(|o| o.expires_at.as_ref()) {
            body.insert(String::from("expiresAt"), Value::String(expires.clone()));
        }
        if let Some(tenants) = options.and_then(|o| o.tenants.as_ref()) {
            body.insert(String::from("tenants"), json!(tenants));
        }
        if let Some(project_databases) = options.and_then(|o| o.project_databases) {
            body.insert(String::from("projectDatabases"), Value::Bool(project_databases));
        }
        let call = Call::post(path_of(&["projects", project_id, "keys"])?, options.map(|o| &o.request)).json(&body)?;
        self.transport.json(call).await
    }

    pub async fn update_key(&self, project_id: &str, key_id: &str, request: &UpdateApiKeyRequest, options: Option<&RequestOptions>) -> SdkResult<ApiKeyInfo> {
        let call = Call::new(Method::PATCH, path_of(&["projects", project_id, "keys", key_id])?, options).json(request)?;
        self.transport.json(call).await
    }

    pub async fn list_key_tenants(&self, project_id: &str, key_id: &str, options: Option<&RequestOptions>) -> SdkResult<KeyTenantReachResponse> {
        self.transport.json(Call::get(path_of(&["projects", project_id, "keys", key_id, "tenants"])?, options)).await
    }

    pub async fn issue_tenant_token(&self, project_id: &str, request: &IssueTenantTokenRequest, options: Option<&RequestOptions>) -> SdkResult<TenantTokenResponse> {
        let call = Call::post(path_of(&["projects", project_id, "tenant-tokens"])?, options).json(request)?;
        self.transport.json(call).await
    }

    pub async fn current_key(&self, options: Option<&RequestOptions>) -> SdkResult<CurrentKeyInfo> {
        self.transport.json(Call::get(String::from("/auth/key"), options)).await
    }

    pub async fn rotate_key(&self, project_id: &str, key_id: &str, options: Option<&RequestOptions>) -> SdkResult<CreatedApiKeyResponse> {
        self.transport.json(Call::post(path_of(&["projects", project_id, "keys", key_id, "rotate"])?, options)).await
    }

    pub async fn revoke_key(&self, project_id: &str, key_id: &str, options: Option<&RequestOptions>) -> SdkResult<DeletedResponse> {
        self.transport.json(Call::delete(path_of(&["projects", project_id, "keys", key_id])?, options)).await
    }

    pub async fn list_databases_page(&self, project_id: &str, page: Option<&PageOptions>, options: Option<&RequestOptions>) -> SdkResult<Page<DatabaseInfo>> {
        self.transport.page(Call::get(path_of(&["projects", project_id, "databases"])?, options).page(page)).await
    }

    pub async fn list_databases(&self, project_id: &str, page: Option<&PageOptions>, options: Option<&RequestOptions>) -> SdkResult<Vec<DatabaseInfo>> {
        Ok(self.list_databases_page(project_id, page, options).await?.items)
    }

    pub async fn get_database(&self, project_id: &str, database: &str, options: Option<&RequestOptions>) -> SdkResult<DatabaseDetails> {
        self.transport.json(Call::get(path_of(&["projects", project_id, "databases", database])?, options)).await
    }

    pub async fn create_database(&self, project_id: &str, name: &str, options: Option<&RequestOptions>) -> SdkResult<DatabaseInfo> {
        let call = Call::post(path_of(&["projects", project_id, "databases"])?, options).json(&json!({ "name": name }))?;
        self.transport.json(call).await
    }

    pub async fn create_database_with_options(&self, project_id: &str, name: &str, options: &CreateDatabaseOptions) -> SdkResult<DatabaseInfo> {
        let mut body = Map::new();
        body.insert(String::from("name"), Value::String(name.to_owned()));
        if let Some(regions) = &options.regions {
            body.insert(String::from("regions"), json!(regions));
        }
        if let Some(consistency) = options.consistency {
            body.insert(String::from("consistency"), json!(consistency));
        }
        let call = Call::post(path_of(&["projects", project_id, "databases"])?, Some(&options.request)).json(&body)?;
        self.transport.json(call).await
    }

    pub async fn set_database_consistency(&self, project_id: &str, database: &str, consistency: DatabaseConsistency, options: Option<&RequestOptions>) -> SdkResult<DatabaseInfo> {
        let call = Call::patch(path_of(&["projects", project_id, "databases", database])?, options).idempotent(true).json(&json!({ "consistency": consistency }))?;
        self.transport.json(call).await
    }

    pub async fn delete_database(&self, project_id: &str, database: &str, options: Option<&RequestOptions>) -> SdkResult<DeletedResponse> {
        self.transport.json(Call::delete(path_of(&["projects", project_id, "databases", database])?, options)).await
    }

    pub async fn list_members(&self, project_id: &str, options: Option<&RequestOptions>) -> SdkResult<ProjectMembersResponse> {
        self.transport.json(Call::get(path_of(&["projects", project_id, "members"])?, options)).await
    }

    pub async fn invite_member(&self, project_id: &str, email: &str, role: ProjectRole, options: Option<&RequestOptions>) -> SdkResult<CreatedProjectInviteResponse> {
        let call = Call::post(path_of(&["projects", project_id, "members", "invite"])?, options).json(&json!({ "email": email, "role": role }))?;
        self.transport.json(call).await
    }

    pub async fn accept_invite(&self, token: &str, options: Option<&RequestOptions>) -> SdkResult<AcceptedProjectInviteResponse> {
        let call = Call::post(path_of(&["projects", "invites", "accept"])?, options).json(&json!({ "token": token }))?;
        self.transport.json(call).await
    }

    pub async fn preview_invite(&self, token: &str, options: Option<&RequestOptions>) -> SdkResult<ProjectInvitePreview> {
        let call = Call::post(path_of(&["projects", "invites", "preview"])?, options).idempotent(true).json(&json!({ "token": token }))?;
        self.transport.json(call).await
    }

    pub async fn update_member_role(&self, project_id: &str, user_id: &str, role: ProjectRole, options: Option<&RequestOptions>) -> SdkResult<ProjectMemberRoleResponse> {
        let call = Call::new(Method::PATCH, path_of(&["projects", project_id, "members", user_id])?, options).json(&json!({ "role": role }))?;
        self.transport.json(call).await
    }

    pub async fn remove_member(&self, project_id: &str, user_id: &str, options: Option<&RemoveMemberOptions>) -> SdkResult<RemovedProjectMemberResponse> {
        let revoke_created = options.map(|o| o.revoke_created) == Some(true);
        let call = Call::delete(path_of(&["projects", project_id, "members", user_id])?, options.map(|o| &o.request))
            .query("revokeCreated", revoke_created.then(|| String::from("true")));
        self.transport.json(call).await
    }

    pub async fn preview_remove_member(&self, project_id: &str, user_id: &str, options: Option<&RequestOptions>) -> SdkResult<RemovedProjectMemberResponse> {
        self.transport.json(Call::get(path_of(&["projects", project_id, "members", user_id, "removal-preview"])?, options)).await
    }

    pub async fn revoke_invite(&self, project_id: &str, invite_id: &str, options: Option<&RequestOptions>) -> SdkResult<DeletedResponse> {
        self.transport.json(Call::delete(path_of(&["projects", project_id, "invites", invite_id])?, options)).await
    }

    pub async fn list_audit_logs(&self, project_id: &str, options: Option<&ListAuditLogsOptions>) -> SdkResult<Page<AuditLogEntry>> {
        let call = Call::get(path_of(&["projects", project_id, "audit"])?, options.map(|o| &o.request))
            .query("limit", options.and_then(|o| o.limit).map(|l| l.to_string()))
            .query("cursor", options.and_then(|o| o.cursor.clone()).filter(|c| !c.is_empty()))
            .query("action", options.and_then(|o| o.action.clone()).filter(|a| !a.is_empty()));
        self.transport.page(call).await
    }

}
