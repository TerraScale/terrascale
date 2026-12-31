use reqwest::Method;

use crate::database::Database;
use crate::error::{SdkError, SdkResult};
use crate::models::DatabaseInfo;
use crate::models_tenancy::{
    DatabaseDirectoryOptions, DatabaseDirectoryPage, EnsureTenantRequest,
    ProvisionedTenantDatabase, SchemaRolloutRequest, SchemaRolloutResult, SchemaTemplateInfo,
    SchemaTemplateList, SchemaTemplateRequest, TenancySettings, TenantDatabaseSpec, TenantInfo,
    TenantListOptions, TenantListResponse,
};
use crate::models_tenancy_jobs::{
    DatabaseHandlesRequest, PersonalDatabaseOptions, ProvisioningIssue, ProvisioningIssuePage,
    SchemaRolloutJob, SchemaRolloutJobAction, SchemaRolloutJobPage, SchemaRolloutJobRequest,
    MAX_RESOLVE_DATABASES,
};
use crate::pagination::PageOptions;
use crate::path::path_of;
use crate::transport::{Call, RequestOptions, Transport};

fn non_empty(value: Option<&String>) -> Option<String> {
    value.filter(|v| !v.is_empty()).cloned()
}

#[derive(Debug, Clone)]
pub struct Tenancy {
    transport: Transport,
    project_id: String,
}

impl Tenancy {
    pub(crate) fn new(transport: Transport, project_id: String) -> Self {
        Self {
            transport,
            project_id,
        }
    }

    pub fn project_id(&self) -> &str {
        &self.project_id
    }

    pub fn db(&self, info: &DatabaseInfo) -> Database {
        let project_id = if info.project_id.is_empty() {
            self.project_id.clone()
        } else {
            info.project_id.clone()
        };
        Database::new(self.transport.clone(), Some(project_id), info.name.clone())
    }

    fn path(&self, rest: &[&str]) -> SdkResult<String> {
        let mut segments = Vec::with_capacity(rest.len() + 2);
        segments.push("projects");
        segments.push(self.project_id.as_str());
        segments.extend_from_slice(rest);
        path_of(&segments)
    }

    pub async fn settings(&self, options: Option<&RequestOptions>) -> SdkResult<TenancySettings> {
        self.transport
            .json(Call::get(self.path(&["tenancy"])?, options))
            .await
    }

    pub async fn update_settings(
        &self,
        settings: &TenancySettings,
        options: Option<&RequestOptions>,
    ) -> SdkResult<TenancySettings> {
        let call = Call::new(Method::PUT, self.path(&["tenancy"])?, options)
            .idempotent(true)
            .json(settings)?;
        self.transport.json(call).await
    }

    pub async fn list_tenants(
        &self,
        query: Option<&TenantListOptions>,
        options: Option<&RequestOptions>,
    ) -> SdkResult<TenantListResponse> {
        let call = Call::get(self.path(&["tenants"])?, options).queries(vec![
            ("search", non_empty(query.and_then(|q| q.search.as_ref()))),
            (
                "type",
                non_empty(query.and_then(|q| q.tenant_type.as_ref())),
            ),
            ("limit", query.and_then(|q| q.limit).map(|l| l.to_string())),
            ("cursor", non_empty(query.and_then(|q| q.cursor.as_ref()))),
        ]);
        self.transport.json(call).await
    }

    pub async fn ensure_tenant(
        &self,
        request: &EnsureTenantRequest,
        options: Option<&RequestOptions>,
    ) -> SdkResult<TenantInfo> {
        let call = Call::post(self.path(&["tenants"])?, options)
            .idempotent(true)
            .json(request)?;
        self.transport.json(call).await
    }

    pub async fn get_personal_tenant(
        &self,
        app: &str,
        user_id: &str,
        options: Option<&RequestOptions>,
    ) -> SdkResult<TenantInfo> {
        let path = self.path(&["apps", app, "users", user_id, "tenant"])?;
        self.transport.json(Call::get(path, options)).await
    }

    pub async fn get_personal_database(
        &self,
        app: &str,
        user_id: &str,
        query: Option<&PersonalDatabaseOptions>,
        options: Option<&RequestOptions>,
    ) -> SdkResult<DatabaseInfo> {
        let defaults = PersonalDatabaseOptions::default();
        let query = query.unwrap_or(&defaults);
        let pick = |value: &String, fallback: &String| {
            Some(if value.is_empty() { fallback } else { value }.clone())
        };
        let path = self.path(&["apps", app, "users", user_id, "database"])?;
        let call = Call::get(path, options).queries(vec![
            ("name", pick(&query.name, &defaults.name)),
            ("environment", pick(&query.environment, &defaults.environment)),
            ("service", pick(&query.service, &defaults.service)),
        ]);
        self.transport.json(call).await
    }

    pub async fn personal_db(
        &self,
        app: &str,
        user_id: &str,
        query: Option<&PersonalDatabaseOptions>,
        options: Option<&RequestOptions>,
    ) -> SdkResult<(Database, DatabaseInfo)> {
        let info = self
            .get_personal_database(app, user_id, query, options)
            .await?;
        Ok((self.db(&info), info))
    }

    pub async fn list_provisioning_issues(
        &self,
        page: Option<&PageOptions>,
        options: Option<&RequestOptions>,
    ) -> SdkResult<ProvisioningIssuePage> {
        self.transport
            .json(Call::get(self.path(&["tenancy", "issues"])?, options).page(page))
            .await
    }

    pub async fn retry_provisioning(
        &self,
        issue_id: &str,
        options: Option<&RequestOptions>,
    ) -> SdkResult<ProvisioningIssue> {
        let path = self.path(&["tenancy", "issues", issue_id, "retry"])?;
        let call = Call::post(path, options).json(&serde_json::json!({}))?;
        self.transport.json(call).await
    }

    pub async fn get_tenant(
        &self,
        tenant_id: &str,
        options: Option<&RequestOptions>,
    ) -> SdkResult<TenantInfo> {
        self.transport
            .json(Call::get(self.path(&["tenants", tenant_id])?, options))
            .await
    }

    pub async fn ensure_tenant_database(
        &self,
        tenant_id: &str,
        spec: &TenantDatabaseSpec,
        options: Option<&RequestOptions>,
    ) -> SdkResult<DatabaseInfo> {
        let call = Call::post(self.path(&["tenants", tenant_id, "databases"])?, options)
            .idempotent(true)
            .json(spec)?;
        self.transport.json(call).await
    }

    pub async fn tenant_db(
        &self,
        tenant_id: &str,
        spec: &TenantDatabaseSpec,
        options: Option<&RequestOptions>,
    ) -> SdkResult<(Database, DatabaseInfo)> {
        let info = self
            .ensure_tenant_database(tenant_id, spec, options)
            .await?;
        Ok((self.db(&info), info))
    }

    pub async fn database_directory(
        &self,
        query: Option<&DatabaseDirectoryOptions>,
        options: Option<&RequestOptions>,
    ) -> SdkResult<DatabaseDirectoryPage> {
        let across_tenants = query.is_some_and(|q| q.across_tenants);
        if across_tenants && non_empty(query.and_then(|q| q.tenant_id.as_ref())).is_some() {
            return Err(SdkError::validation_error(
                "across_tenants cannot be combined with tenant_id.",
            ));
        }
        let call = Call::get(self.path(&["database-directory"])?, options).queries(vec![
            ("search", non_empty(query.and_then(|q| q.search.as_ref()))),
            (
                "tenantId",
                non_empty(query.and_then(|q| q.tenant_id.as_ref())),
            ),
            (
                "environment",
                non_empty(query.and_then(|q| q.environment.as_ref())),
            ),
            ("service", non_empty(query.and_then(|q| q.service.as_ref()))),
            ("limit", query.and_then(|q| q.limit).map(|l| l.to_string())),
            ("cursor", non_empty(query.and_then(|q| q.cursor.as_ref()))),
            ("acrossTenants", across_tenants.then(|| "true".to_owned())),
            ("template", non_empty(query.and_then(|q| q.template.as_ref()))),
            ("version", query.and_then(|q| q.version).map(|v| v.to_string())),
            ("state", non_empty(query.and_then(|q| q.state.as_ref()))),
            (
                "onlyRevisions",
                query
                    .is_some_and(|q| q.only_revisions)
                    .then(|| "true".to_owned()),
            ),
        ]);
        self.transport.json(call).await
    }

    pub async fn resolve_databases(
        &self,
        names: &[String],
        options: Option<&RequestOptions>,
    ) -> SdkResult<DatabaseDirectoryPage> {
        if names.len() > MAX_RESOLVE_DATABASES {
            return Err(SdkError::validation_error(format!(
                "resolve_databases accepts at most {MAX_RESOLVE_DATABASES} names; got {}.",
                names.len()
            )));
        }
        let body = DatabaseHandlesRequest {
            names: names.to_vec(),
        };
        let call =
            Call::post(self.path(&["database-directory", "resolve"])?, options).json(&body)?;
        self.transport.json(call).await
    }

    pub async fn create_schema_rollout_job(
        &self,
        request: &SchemaRolloutJobRequest,
        options: Option<&RequestOptions>,
    ) -> SdkResult<SchemaRolloutJob> {
        if request.template.is_empty() {
            return Err(SdkError::validation_error("template is required."));
        }
        if request.version < 1 {
            return Err(SdkError::validation_error("version must be at least 1."));
        }
        if request.from_version.is_some_and(|from| from > request.version) {
            return Err(SdkError::validation_error(format!(
                "from_version must not exceed version {}; downgrades are not supported.",
                request.version
            )));
        }
        let call = Call::post(self.path(&["schema-rollout-jobs"])?, options).json(request)?;
        self.transport.json(call).await
    }

    pub async fn list_schema_rollout_jobs(
        &self,
        page: Option<&PageOptions>,
        options: Option<&RequestOptions>,
    ) -> SdkResult<SchemaRolloutJobPage> {
        self.transport
            .json(Call::get(self.path(&["schema-rollout-jobs"])?, options).page(page))
            .await
    }

    pub async fn control_schema_rollout_job(
        &self,
        job_id: &str,
        action: SchemaRolloutJobAction,
        options: Option<&RequestOptions>,
    ) -> SdkResult<SchemaRolloutJob> {
        let path = self.path(&["schema-rollout-jobs", job_id, action.as_str()])?;
        let call = Call::post(path, options).json(&serde_json::json!({}))?;
        self.transport.json(call).await
    }

    pub async fn pause_schema_rollout_job(
        &self,
        job_id: &str,
        options: Option<&RequestOptions>,
    ) -> SdkResult<SchemaRolloutJob> {
        self.control_schema_rollout_job(job_id, SchemaRolloutJobAction::Pause, options)
            .await
    }

    pub async fn resume_schema_rollout_job(
        &self,
        job_id: &str,
        options: Option<&RequestOptions>,
    ) -> SdkResult<SchemaRolloutJob> {
        self.control_schema_rollout_job(job_id, SchemaRolloutJobAction::Resume, options)
            .await
    }

    pub async fn retry_schema_rollout_job(
        &self,
        job_id: &str,
        options: Option<&RequestOptions>,
    ) -> SdkResult<SchemaRolloutJob> {
        self.control_schema_rollout_job(job_id, SchemaRolloutJobAction::Retry, options)
            .await
    }

    pub async fn list_schema_templates(
        &self,
        page: Option<&PageOptions>,
        options: Option<&RequestOptions>,
    ) -> SdkResult<SchemaTemplateList> {
        self.transport
            .json(Call::get(self.path(&["schema-templates"])?, options).page(page))
            .await
    }

    pub async fn get_schema_template(
        &self,
        template: &str,
        version: i32,
        options: Option<&RequestOptions>,
    ) -> SdkResult<SchemaTemplateInfo> {
        let path = self.path(&["schema-templates", template, &version.to_string()])?;
        self.transport.json(Call::get(path, options)).await
    }

    pub async fn create_schema_template(
        &self,
        request: &SchemaTemplateRequest,
        options: Option<&RequestOptions>,
    ) -> SdkResult<SchemaTemplateInfo> {
        let call = Call::post(self.path(&["schema-templates"])?, options).json(request)?;
        self.transport.json(call).await
    }

    pub async fn rollout_schema(
        &self,
        request: &SchemaRolloutRequest,
        options: Option<&RequestOptions>,
    ) -> SdkResult<SchemaRolloutResult> {
        let call = Call::post(self.path(&["schema-rollouts"])?, options).json(request)?;
        self.transport.json(call).await
    }

    pub async fn provision_tenant_database(
        &self,
        tenant: &EnsureTenantRequest,
        spec: &TenantDatabaseSpec,
        options: Option<&RequestOptions>,
    ) -> SdkResult<ProvisionedTenantDatabase> {
        let tenant = self.ensure_tenant(tenant, options).await?;
        let database = self
            .ensure_tenant_database(&tenant.id, spec, options)
            .await?;
        Ok(ProvisionedTenantDatabase { tenant, database })
    }

    pub async fn preview_schema_rollout(
        &self,
        template: &str,
        version: i32,
        databases: &[String],
        options: Option<&RequestOptions>,
    ) -> SdkResult<SchemaRolloutResult> {
        self.rollout(template, version, databases, true, options)
            .await
    }

    pub async fn apply_schema_rollout(
        &self,
        template: &str,
        version: i32,
        databases: &[String],
        options: Option<&RequestOptions>,
    ) -> SdkResult<SchemaRolloutResult> {
        self.rollout(template, version, databases, false, options)
            .await
    }

    async fn rollout(
        &self,
        template: &str,
        version: i32,
        databases: &[String],
        preview: bool,
        options: Option<&RequestOptions>,
    ) -> SdkResult<SchemaRolloutResult> {
        let request = SchemaRolloutRequest {
            template: template.to_owned(),
            version,
            databases: databases.to_vec(),
            preview: Some(preview),
        };
        self.rollout_schema(&request, options).await
    }
}
