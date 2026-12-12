use serde::de::DeserializeOwned;
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::fmt;

use crate::error::{SdkError, SdkResult};
use crate::path::path_of;
use crate::redact::{redacted_debug, Redacted};
use crate::transport::{Call, RequestOptions, Transport};

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum QueueJobStatus {
    Pending,
    Leased,
    Completed,
    Cancelled,
    Failed,
    Unconfirmed,
}

impl QueueJobStatus {
    pub const fn as_str(self) -> &'static str {
        match self {
            Self::Pending => "pending",
            Self::Leased => "leased",
            Self::Completed => "completed",
            Self::Cancelled => "cancelled",
            Self::Failed => "failed",
            Self::Unconfirmed => "unconfirmed",
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct QueueJob {
    pub id: String,
    pub queue: String,
    pub status: QueueJobStatus,
    pub available_at: String,
    pub attempts: u32,
    pub created_at: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub completed_at: Option<String>,
}

#[derive(Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct EnqueueJobRequest<T = Value> {
    pub key: String,
    pub payload: T,
    #[serde(default)]
    pub delay_seconds: u32,
}

impl<T> EnqueueJobRequest<T> {
    pub fn new(key: impl Into<String>, payload: T) -> Self {
        Self { key: key.into(), payload, delay_seconds: 0 }
    }

    pub fn delay_seconds(mut self, seconds: u32) -> Self {
        self.delay_seconds = seconds;
        self
    }
}

impl<T> fmt::Debug for EnqueueJobRequest<T> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("EnqueueJobRequest")
            .field("key", &Redacted)
            .field("payload", &Redacted)
            .field("delay_seconds", &self.delay_seconds)
            .finish()
    }
}

#[derive(Clone, PartialEq, Eq)]
pub struct JobLease<T = Value> {
    pub job: QueueJob,
    pub receipt: String,
    pub payload: T,
    pub expires_at: String,
}

impl<T> fmt::Debug for JobLease<T> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("JobLease")
            .field("job", &self.job)
            .field("receipt", &Redacted)
            .field("payload", &Redacted)
            .field("expires_at", &self.expires_at)
            .finish()
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct LeaseResponse<T> {
    job: Option<QueueJob>,
    receipt: Option<String>,
    payload: Option<T>,
    expires_at: Option<String>,
}

#[derive(Serialize)]
struct LeaseRequest {
    seconds: u32,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct ReceiptRequest<'a> {
    receipt: &'a str,
    #[serde(skip_serializing_if = "Option::is_none")]
    delay_seconds: Option<u32>,
}

#[derive(Debug, Clone)]
pub struct Queue {
    transport: Transport,
    project_id: String,
    name: String,
}

impl Queue {
    pub(crate) fn new(transport: Transport, project_id: &str, name: &str) -> Self {
        Self { transport, project_id: project_id.to_owned(), name: name.to_owned() }
    }

    pub async fn enqueue<T: Serialize>(&self, input: &EnqueueJobRequest<T>, options: Option<&RequestOptions>) -> SdkResult<QueueJob> {
        let path = path_of(&["projects", &self.project_id, "queues", &self.name, "jobs"])?;
        let idempotent = !input.key.trim().is_empty();
        self.transport.json(Call::post(path, options).idempotent(idempotent).json(input)?).await
    }

    pub async fn get(&self, id: &str, options: Option<&RequestOptions>) -> SdkResult<QueueJob> {
        let path = path_of(&["projects", &self.project_id, "queues", &self.name, "jobs", id])?;
        self.transport.json(Call::get(path, options)).await
    }

    pub async fn lease<T: DeserializeOwned>(&self, seconds: u32, options: Option<&RequestOptions>) -> SdkResult<Option<JobLease<T>>> {
        let path = path_of(&["projects", &self.project_id, "queues", &self.name, "lease"])?;
        let request = Call::post(path, options).json(&LeaseRequest { seconds })?;
        let response: LeaseResponse<T> = self.transport.json(request).await?;
        match (response.job, response.receipt, response.payload, response.expires_at) {
            (None, None, None, None) => Ok(None),
            (Some(job), Some(receipt), Some(payload), Some(expires_at))
                if job.status == QueueJobStatus::Leased
                    && job.queue == self.name
                    && !job.id.is_empty()
                    && !receipt.is_empty()
                    && !expires_at.is_empty() =>
            {
                Ok(Some(JobLease { job, receipt, payload, expires_at }))
            }
            _ => Err(SdkError::invalid_json("Expected a job lease or an empty queue response.", None)),
        }
    }

    pub async fn complete(&self, id: &str, receipt: &str, options: Option<&RequestOptions>) -> SdkResult<QueueJob> {
        let path = self.action_path(id, "complete")?;
        let request = ReceiptRequest { receipt, delay_seconds: None };
        self.transport.json(Call::post(path, options).idempotent(true).json(&request)?).await
    }

    pub async fn release(&self, id: &str, receipt: &str, delay_seconds: u32, options: Option<&RequestOptions>) -> SdkResult<QueueJob> {
        let path = self.action_path(id, "release")?;
        let request = ReceiptRequest { receipt, delay_seconds: Some(delay_seconds) };
        self.transport.json(Call::post(path, options).json(&request)?).await
    }

    pub async fn cancel(&self, id: &str, options: Option<&RequestOptions>) -> SdkResult<QueueJob> {
        let path = self.action_path(id, "cancel")?;
        self.transport.json(Call::post(path, options).idempotent(true)).await
    }

    fn action_path(&self, id: &str, action: &str) -> SdkResult<String> {
        path_of(&["projects", &self.project_id, "queues", &self.name, "jobs", id, action])
    }
}

#[derive(Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ProjectEmailRequest {
    pub key: String,
    pub to: String,
    pub subject: String,
    pub text: String,
    #[serde(default)]
    pub delay_seconds: u32,
}

impl ProjectEmailRequest {
    pub fn new(key: impl Into<String>, to: impl Into<String>, subject: impl Into<String>, text: impl Into<String>) -> Self {
        Self { key: key.into(), to: to.into(), subject: subject.into(), text: text.into(), delay_seconds: 0 }
    }

    pub fn delay_seconds(mut self, seconds: u32) -> Self {
        self.delay_seconds = seconds;
        self
    }
}

redacted_debug!(ProjectEmailRequest { delay_seconds } secret { key, to, subject, text });

#[derive(Debug, Clone)]
pub struct ProjectEmail {
    queue: Queue,
}

impl ProjectEmail {
    pub(crate) fn new(transport: Transport, project_id: &str) -> Self {
        Self { queue: Queue::new(transport, project_id, "ts-email") }
    }

    pub async fn send(&self, input: &ProjectEmailRequest, options: Option<&RequestOptions>) -> SdkResult<QueueJob> {
        let path = path_of(&["projects", &self.queue.project_id, "email"])?;
        let idempotent = !input.key.trim().is_empty();
        self.queue.transport.json(Call::post(path, options).idempotent(idempotent).json(input)?).await
    }

    pub async fn get(&self, id: &str, options: Option<&RequestOptions>) -> SdkResult<QueueJob> {
        self.queue.get(id, options).await
    }

    pub async fn cancel(&self, id: &str, options: Option<&RequestOptions>) -> SdkResult<QueueJob> {
        self.queue.cancel(id, options).await
    }
}
