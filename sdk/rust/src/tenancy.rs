use reqwest::Method;

use crate::database::Database;
use crate::error::SdkResult;
use crate::models::DatabaseInfo;
use crate::models_tenancy::{
    DatabaseDirectoryOptions, DatabaseDirectoryPage, EnsureTenantRequest,
    ProvisionedTenantDatabase, SchemaRolloutRequest, SchemaRolloutResult, SchemaTemplateInfo,
    SchemaTemplateList, SchemaTemplateRequest, TenancySettings, TenantDatabaseSpec, TenantInfo,
    TenantListOptions, TenantListResponse,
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
        ]);
        self.transport.json(call).await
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
