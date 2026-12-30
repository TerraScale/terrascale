use reqwest::header::AUTHORIZATION;
use reqwest::Method;
use serde_json::{json, Map, Value};

use crate::database::Database;
use crate::enums::AnalyticsRange;
use crate::error::SdkResult;
use crate::models::{DatabaseConsistency, DatabaseDetails, DatabaseInfo, DeletedResponse, ItemsEnvelope, Page};
use crate::models_account::{
    AccountUsage, BillingPlan, BillingPortalSession, BillingSubscription, CheckoutSession, CreatedOAuthClientResponse,
    DiscoveryResponse, HealthResponse, JsonWebKeySet, MetricsSummary, OAuthClientInfo, OAuthRevokeResponse,
    OAuthTokenResponse, OidcUserInfo, OpenIdConfiguration, ProjectAnalytics, ProjectUsage, RegionPeer, RequestBudget, SetRequestBudget, SetStorageBudget, StorageBudget,
};
use crate::pagination::PageOptions;
use crate::path::{form_body, path_of, scoped_path};
use crate::projects::CreateDatabaseOptions;
use crate::transport::{Call, RequestOptions, Transport};

const FORM_CONTENT_TYPE: &str = "application/x-www-form-urlencoded";

#[derive(Debug, Clone)]
pub struct Billing {
    transport: Transport,
}

impl Billing {
    pub(crate) fn new(transport: Transport) -> Self {
        Self { transport }
    }

    pub async fn plans(&self, options: Option<&RequestOptions>) -> SdkResult<Vec<BillingPlan>> {
        let envelope: ItemsEnvelope<BillingPlan> = self.transport.json(Call::get(String::from("/billing/plans"), options)).await?;
        Ok(envelope.items)
    }

    pub async fn subscription(&self, options: Option<&RequestOptions>) -> SdkResult<BillingSubscription> {
        self.transport.json(Call::get(String::from("/billing/subscription"), options)).await
    }

    pub async fn checkout(&self, plan_slug: &str, success_url: &str, cancel_url: &str, options: Option<&RequestOptions>) -> SdkResult<CheckoutSession> {
        let body = json!({ "planSlug": plan_slug, "successUrl": success_url, "cancelUrl": cancel_url });
        self.transport.json(Call::post(String::from("/billing/checkout"), options).json(&body)?).await
    }

    pub async fn portal(&self, return_url: &str, options: Option<&RequestOptions>) -> SdkResult<BillingPortalSession> {
        self.transport.json(Call::post(String::from("/billing/portal"), options).json(&json!({ "returnUrl": return_url }))?).await
    }

    pub async fn set_request_budget(&self, input: &SetRequestBudget, options: Option<&RequestOptions>) -> SdkResult<RequestBudget> {
        self.transport.json(Call::post(String::from("/billing/request-budget"), options).json(input)?).await
    }

    pub async fn set_storage_budget(&self, input: &SetStorageBudget, options: Option<&RequestOptions>) -> SdkResult<StorageBudget> {
        self.transport.json(Call::post(String::from("/billing/storage-budget"), options).json(input)?).await
    }

    pub async fn account_usage(&self, options: Option<&RequestOptions>) -> SdkResult<AccountUsage> {
        self.transport.json(Call::get(String::from("/billing/usage"), options)).await
    }

    pub async fn usage(&self, project_id: Option<&str>, options: Option<&RequestOptions>) -> SdkResult<ProjectUsage> {
        self.transport.json(Call::get(scoped_path(project_id, &["usage"])?, options)).await
    }
}

#[derive(Debug, Clone)]
pub struct Analytics {
    transport: Transport,
}

impl Analytics {
    pub(crate) fn new(transport: Transport) -> Self {
        Self { transport }
    }

    pub async fn get(&self, project_id: Option<&str>, range: Option<AnalyticsRange>, database: Option<&str>, options: Option<&RequestOptions>) -> SdkResult<ProjectAnalytics> {
        let call = Call::get(scoped_path(project_id, &["analytics"])?, options)
            .query("range", range.map(|r| r.as_str().to_owned()))
            .query("database", database.map(str::to_owned));
        self.transport.json(call).await
    }

    pub async fn metrics_summary(&self, project_id: Option<&str>, range: Option<AnalyticsRange>, options: Option<&RequestOptions>) -> SdkResult<MetricsSummary> {
        let call = Call::get(scoped_path(project_id, &["metrics", "summary"])?, options).query("range", range.map(|r| r.as_str().to_owned()));
        self.transport.json(call).await
    }
}

#[derive(Debug, Clone)]
pub struct Discovery {
    transport: Transport,
}

impl Discovery {
    pub(crate) fn new(transport: Transport) -> Self {
        Self { transport }
    }

    pub async fn health(&self, options: Option<&RequestOptions>) -> SdkResult<HealthResponse> {
        self.transport.json(Call::get(String::from("/health"), options)).await
    }

    pub async fn ready(&self, options: Option<&RequestOptions>) -> SdkResult<HealthResponse> {
        self.transport.json(Call::get(String::from("/ready"), options)).await
    }

    pub async fn discovery(&self, options: Option<&RequestOptions>) -> SdkResult<DiscoveryResponse> {
        self.transport.json(Call::get(String::from("/discovery"), options)).await
    }

    pub async fn regions(&self, options: Option<&RequestOptions>) -> SdkResult<Vec<RegionPeer>> {
        self.transport.json(Call::get(String::from("/regions"), options)).await
    }

    pub async fn openid_configuration(&self, options: Option<&RequestOptions>) -> SdkResult<OpenIdConfiguration> {
        self.transport.json(Call::get(String::from("/.well-known/openid-configuration"), options)).await
    }

    pub async fn jwks(&self, options: Option<&RequestOptions>) -> SdkResult<JsonWebKeySet> {
        self.transport.json(Call::get(String::from("/.well-known/jwks.json"), options)).await
    }
}

#[derive(Debug, Clone)]
pub struct Databases {
    transport: Transport,
}

impl Databases {
    pub(crate) fn new(transport: Transport) -> Self {
        Self { transport }
    }

    pub async fn list_page(&self, page: Option<&PageOptions>, options: Option<&RequestOptions>) -> SdkResult<Page<DatabaseInfo>> {
        self.transport.page(Call::get(String::from("/databases"), options).page(page)).await
    }

    pub async fn list(&self, page: Option<&PageOptions>, options: Option<&RequestOptions>) -> SdkResult<Vec<DatabaseInfo>> {
        Ok(self.list_page(page, options).await?.items)
    }

    pub async fn create(&self, name: &str, options: Option<&RequestOptions>) -> SdkResult<DatabaseInfo> {
        self.transport.json(Call::post(String::from("/databases"), options).json(&json!({ "name": name }))?).await
    }

    pub async fn create_with_options(&self, name: &str, options: &CreateDatabaseOptions) -> SdkResult<DatabaseInfo> {
        let mut body = Map::new();
        body.insert(String::from("name"), Value::String(name.to_owned()));
        if let Some(regions) = &options.regions {
            body.insert(String::from("regions"), json!(regions));
        }
        if let Some(consistency) = options.consistency {
            body.insert(String::from("consistency"), json!(consistency));
        }
        let call = Call::post(String::from("/databases"), Some(&options.request)).json(&body)?;
        self.transport.json(call).await
    }

    pub async fn set_consistency(&self, name: &str, consistency: DatabaseConsistency, options: Option<&RequestOptions>) -> SdkResult<DatabaseInfo> {
        let call = Call::patch(path_of(&["databases", name])?, options).idempotent(true).json(&json!({ "consistency": consistency }))?;
        self.transport.json(call).await
    }

    pub async fn get(&self, name: &str, options: Option<&RequestOptions>) -> SdkResult<DatabaseDetails> {
        self.transport.json(Call::get(path_of(&["databases", name])?, options)).await
    }

    pub async fn delete(&self, name: &str, options: Option<&RequestOptions>) -> SdkResult<DeletedResponse> {
        self.transport.json(Call::delete(path_of(&["databases", name])?, options)).await
    }

    pub fn db(&self, name: &str) -> Database {
        Database::new(self.transport.clone(), None, name.to_owned())
    }
}

#[derive(Debug, Clone, Default)]
pub struct CreateOAuthClientRequest {
    pub name: String,
    pub redirect_uris: Vec<String>,
    pub scopes: Option<String>,
    pub is_public: Option<bool>,
}

#[derive(Debug, Clone)]
pub struct OAuthClients {
    transport: Transport,
}

impl OAuthClients {
    pub(crate) fn new(transport: Transport) -> Self {
        Self { transport }
    }

    pub async fn create(&self, project_id: &str, input: &CreateOAuthClientRequest, options: Option<&RequestOptions>) -> SdkResult<CreatedOAuthClientResponse> {
        let mut body = Map::new();
        body.insert(String::from("name"), Value::String(input.name.clone()));
        body.insert(String::from("redirectUris"), json!(input.redirect_uris));
        if let Some(scopes) = &input.scopes {
            body.insert(String::from("scopes"), Value::String(scopes.clone()));
        }
        if let Some(is_public) = input.is_public {
            body.insert(String::from("isPublic"), Value::Bool(is_public));
        }
        let call = Call::post(path_of(&["projects", project_id, "oauth", "clients"])?, options).json(&body)?;
        self.transport.json(call).await
    }

    pub async fn list_page(&self, project_id: &str, page: Option<&PageOptions>, options: Option<&RequestOptions>) -> SdkResult<Page<OAuthClientInfo>> {
        self.transport.page(Call::get(path_of(&["projects", project_id, "oauth", "clients"])?, options).page(page)).await
    }

    pub async fn list(&self, project_id: &str, page: Option<&PageOptions>, options: Option<&RequestOptions>) -> SdkResult<Vec<OAuthClientInfo>> {
        Ok(self.list_page(project_id, page, options).await?.items)
    }

    pub async fn update(&self, project_id: &str, client_id: &str, name: Option<&str>, redirect_uris: Option<&[String]>, options: Option<&RequestOptions>) -> SdkResult<OAuthClientInfo> {
        let mut body = Map::new();
        if let Some(name) = name {
            body.insert(String::from("name"), Value::String(name.to_owned()));
        }
        if let Some(uris) = redirect_uris {
            body.insert(String::from("redirectUris"), json!(uris));
        }
        let call = Call::new(Method::PATCH, path_of(&["projects", project_id, "oauth", "clients", client_id])?, options).json(&body)?;
        self.transport.json(call).await
    }

    pub async fn rotate_secret(&self, project_id: &str, client_id: &str, options: Option<&RequestOptions>) -> SdkResult<CreatedOAuthClientResponse> {
        self.transport.json(Call::post(path_of(&["projects", project_id, "oauth", "clients", client_id, "rotate-secret"])?, options)).await
    }

    pub async fn delete(&self, project_id: &str, client_id: &str, options: Option<&RequestOptions>) -> SdkResult<DeletedResponse> {
        self.transport.json(Call::delete(path_of(&["projects", project_id, "oauth", "clients", client_id])?, options)).await
    }

    async fn form(&self, path: &str, fields: &[(&str, Option<&str>)], options: Option<&RequestOptions>) -> SdkResult<Value> {
        let call = Call::post(path.to_owned(), options).raw(form_body(fields), FORM_CONTENT_TYPE);
        self.transport.json(call).await
    }

    pub async fn exchange_code(&self, code: &str, redirect_uri: &str, code_verifier: &str, client_id: &str, client_secret: Option<&str>, options: Option<&RequestOptions>) -> SdkResult<OAuthTokenResponse> {
        let fields = [
            ("grant_type", Some("authorization_code")),
            ("code", Some(code)),
            ("redirect_uri", Some(redirect_uri)),
            ("code_verifier", Some(code_verifier)),
            ("client_id", Some(client_id)),
            ("client_secret", client_secret),
        ];
        let call = Call::post(String::from("/oauth/token"), options).raw(form_body(&fields), FORM_CONTENT_TYPE);
        self.transport.json(call).await
    }

    pub async fn refresh_token(&self, refresh_token: &str, scope: Option<&str>, client_id: &str, client_secret: Option<&str>, options: Option<&RequestOptions>) -> SdkResult<OAuthTokenResponse> {
        let fields = [
            ("grant_type", Some("refresh_token")),
            ("refresh_token", Some(refresh_token)),
            ("scope", scope),
            ("client_id", Some(client_id)),
            ("client_secret", client_secret),
        ];
        let call = Call::post(String::from("/oauth/token"), options).raw(form_body(&fields), FORM_CONTENT_TYPE);
        self.transport.json(call).await
    }

    pub async fn revoke_token(&self, token: &str, token_type_hint: Option<&str>, client_id: &str, client_secret: Option<&str>, options: Option<&RequestOptions>) -> SdkResult<OAuthRevokeResponse> {
        let fields = [
            ("token", Some(token)),
            ("token_type_hint", token_type_hint),
            ("client_id", Some(client_id)),
            ("client_secret", client_secret),
        ];
        let value = self.form("/oauth/revoke", &fields, options).await?;
        Ok(OAuthRevokeResponse { revoked: value.get("revoked").and_then(Value::as_bool).unwrap_or(false) })
    }

    pub async fn user_info(&self, access_token: Option<&str>, options: Option<&RequestOptions>) -> SdkResult<OidcUserInfo> {
        let bearer = access_token.filter(|t| !t.is_empty()).map(|t| format!("Bearer {t}"));
        let call = Call::get(String::from("/oauth/userinfo"), options).header(AUTHORIZATION, bearer.as_deref())?;
        self.transport.json(call).await
    }
}
