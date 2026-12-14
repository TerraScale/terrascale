use serde::{Deserialize, Serialize};
use reqwest::Method;

use crate::error::SdkResult;
use crate::models::Page;
use crate::models_account::{CreatedWebhookResponse, RotatedWebhookSecretResponse, WebhookDeliveryInfo, WebhookInfo};
use crate::models::DeletedResponse;
use crate::path::scoped_path;
use crate::transport::{Call, RequestOptions, Transport};

#[derive(Debug, Clone, Default, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct CreateWebhookRequest {
    pub url: String,
    pub events: Vec<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub description: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub enabled: Option<bool>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub database: Option<String>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct UpdateWebhookRequest {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub url: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub events: Option<Vec<String>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub enabled: Option<bool>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub description: Option<String>,
}

#[derive(Debug, Clone, Default)]
pub struct ListDeliveriesOptions {
    pub limit: Option<u32>,
    pub before: Option<String>,
    pub request: RequestOptions,
}

#[derive(Deserialize)]
struct WebhookList {
    webhooks: Vec<WebhookInfo>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct DeliveryList {
    deliveries: Vec<WebhookDeliveryInfo>,
    #[serde(default)]
    next_cursor: Option<String>,
}

#[derive(Debug, Clone)]
pub struct Webhooks {
    transport: Transport,
    project_id: Option<String>,
}

impl Webhooks {
    pub(crate) fn new(transport: Transport, project_id: Option<String>) -> Self {
        Self { transport, project_id: project_id.filter(|p| !p.is_empty()) }
    }

    pub fn project_inferred(&self) -> bool {
        self.project_id.is_none()
    }

    fn path(&self, rest: &[&str]) -> SdkResult<String> {
        let mut segments = Vec::with_capacity(rest.len() + 1);
        segments.push("webhooks");
        segments.extend_from_slice(rest);
        scoped_path(self.project_id.as_deref(), &segments)
    }

    pub async fn create(&self, input: &CreateWebhookRequest, options: Option<&RequestOptions>) -> SdkResult<CreatedWebhookResponse> {
        self.transport.json(Call::post(self.path(&[])?, options).json(input)?).await
    }

    pub async fn list(&self, options: Option<&RequestOptions>) -> SdkResult<Vec<WebhookInfo>> {
        let list: WebhookList = self.transport.json(Call::get(self.path(&[])?, options)).await?;
        Ok(list.webhooks)
    }

    pub async fn get(&self, webhook_id: &str, options: Option<&RequestOptions>) -> SdkResult<WebhookInfo> {
        self.transport.json(Call::get(self.path(&[webhook_id])?, options)).await
    }

    pub async fn update(&self, webhook_id: &str, input: &UpdateWebhookRequest, options: Option<&RequestOptions>) -> SdkResult<WebhookInfo> {
        self.transport.json(Call::new(Method::PATCH, self.path(&[webhook_id])?, options).json(input)?).await
    }

    pub async fn delete(&self, webhook_id: &str, options: Option<&RequestOptions>) -> SdkResult<DeletedResponse> {
        self.transport.json(Call::delete(self.path(&[webhook_id])?, options)).await
    }

    pub async fn test(&self, webhook_id: &str, options: Option<&RequestOptions>) -> SdkResult<WebhookDeliveryInfo> {
        self.transport.json(Call::post(self.path(&[webhook_id, "test"])?, options)).await
    }

    pub async fn list_deliveries_page(&self, webhook_id: &str, options: Option<&ListDeliveriesOptions>) -> SdkResult<Page<WebhookDeliveryInfo>> {
        let limit = options.and_then(|o| o.limit).unwrap_or(50);
        let call = Call::get(self.path(&[webhook_id, "deliveries"])?, options.map(|o| &o.request))
            .query("limit", Some(limit.to_string()))
            .query("before", options.and_then(|o| o.before.clone()).filter(|b| !b.is_empty()));
        let list: DeliveryList = self.transport.json(call).await?;
        Ok(Page { items: list.deliveries, next_cursor: list.next_cursor.filter(|c| !c.is_empty()) })
    }

    pub async fn list_deliveries(&self, webhook_id: &str, options: Option<&ListDeliveriesOptions>) -> SdkResult<Vec<WebhookDeliveryInfo>> {
        Ok(self.list_deliveries_page(webhook_id, options).await?.items)
    }

    pub async fn rotate_secret(&self, webhook_id: &str, options: Option<&RequestOptions>) -> SdkResult<RotatedWebhookSecretResponse> {
        self.transport.json(Call::post(self.path(&[webhook_id, "rotate-secret"])?, options)).await
    }

    pub async fn redeliver(&self, webhook_id: &str, delivery_id: &str, options: Option<&RequestOptions>) -> SdkResult<WebhookDeliveryInfo> {
        self.transport.json(Call::post(self.path(&[webhook_id, "deliveries", delivery_id, "redeliver"])?, options)).await
    }
}
