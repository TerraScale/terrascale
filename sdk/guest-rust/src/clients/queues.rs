use serde::de::DeserializeOwned;
use serde::{Deserialize, Serialize};

use crate::error::Result;
use crate::host::{call_required, HostFn};

#[derive(Debug, Clone, Default, PartialEq)]
pub struct QueueSendOptions {
    pub delay_seconds: Option<f64>,
    pub dedupe_key: Option<String>,
    pub database: Option<String>,
}

impl QueueSendOptions {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn delay_seconds(mut self, seconds: f64) -> Self {
        self.delay_seconds = Some(seconds);
        self
    }

    pub fn dedupe_key(mut self, key: impl Into<String>) -> Self {
        self.dedupe_key = Some(key.into());
        self
    }

    pub fn database(mut self, binding: impl Into<String>) -> Self {
        self.database = Some(binding.into());
        self
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct QueueSendResult {
    pub id: String,
    #[serde(default)]
    pub visible_at: Option<String>,
    #[serde(default)]
    pub deduplicated: bool,
    #[serde(default)]
    pub state: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct QueueMessage<T> {
    pub id: String,
    pub queue: String,
    pub payload: T,
    #[serde(default)]
    pub attempt: u32,
    #[serde(default)]
    pub max_attempts: u32,
    #[serde(default)]
    pub enqueued_at: String,
    #[serde(default)]
    pub expires_at: String,
    pub lease: String,
    #[serde(default)]
    pub key: Option<String>,
    #[serde(default)]
    pub last_error: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct QueueAckResult {
    pub id: String,
    pub acked: bool,
}

#[derive(Debug, Clone, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct QueueRetryResult {
    pub id: String,
    pub retried: bool,
    #[serde(default)]
    pub dead_lettered: bool,
    #[serde(default)]
    pub attempt: Option<u32>,
    #[serde(default)]
    pub attempts: Option<u32>,
    #[serde(default)]
    pub visible_at: Option<String>,
    #[serde(default)]
    pub reason: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct QueueDeadLetterResult {
    pub id: String,
    pub dead_lettered: bool,
    #[serde(default)]
    pub reason: Option<String>,
    #[serde(default)]
    pub attempts: Option<u32>,
}

#[derive(Debug, Clone, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct QueueExtendResult {
    pub id: String,
    pub lease: String,
    pub expires_at: String,
}

#[derive(Debug, Clone)]
pub struct Queues {
    queue: String,
    database: Option<String>,
}

impl Queues {
    pub fn new(queue: impl Into<String>) -> Self {
        Self {
            queue: queue.into(),
            database: None,
        }
    }

    pub fn database(mut self, binding: impl Into<String>) -> Self {
        self.database = Some(binding.into());
        self
    }

    pub fn queue(&self) -> &str {
        &self.queue
    }

    pub fn send<T: Serialize>(&self, payload: &T) -> Result<QueueSendResult> {
        self.send_with(payload, &QueueSendOptions::default())
    }

    pub fn send_with<T: Serialize>(
        &self,
        payload: &T,
        options: &QueueSendOptions,
    ) -> Result<QueueSendResult> {
        #[derive(Serialize)]
        #[serde(rename_all = "camelCase")]
        struct Req<'a, P> {
            op: &'static str,
            queue: &'a str,
            #[serde(skip_serializing_if = "Option::is_none")]
            database: Option<&'a str>,
            payload: &'a P,
            #[serde(skip_serializing_if = "Option::is_none")]
            delay_seconds: Option<f64>,
            #[serde(skip_serializing_if = "Option::is_none")]
            dedupe_key: Option<&'a str>,
        }
        let database = options.database.as_deref().or(self.database.as_deref());
        let req = Req {
            op: "send",
            queue: &self.queue,
            database,
            payload,
            delay_seconds: options.delay_seconds,
            dedupe_key: options.dedupe_key.as_deref(),
        };
        let (res, _) = call_required(HostFn::Queues, &req, &[])?;
        Ok(res)
    }

    pub fn receive<T: DeserializeOwned>(
        &self,
        max: Option<u32>,
        lease_seconds: Option<f64>,
    ) -> Result<Vec<QueueMessage<T>>> {
        #[derive(Serialize)]
        #[serde(rename_all = "camelCase")]
        struct Req<'a> {
            op: &'static str,
            queue: &'a str,
            #[serde(skip_serializing_if = "Option::is_none")]
            database: Option<&'a str>,
            #[serde(skip_serializing_if = "Option::is_none")]
            max: Option<u32>,
            #[serde(skip_serializing_if = "Option::is_none")]
            lease_seconds: Option<f64>,
        }
        #[derive(Deserialize)]
        struct Res<M> {
            messages: Vec<QueueMessage<M>>,
        }
        let req = Req {
            op: "receive",
            queue: &self.queue,
            database: self.database.as_deref(),
            max,
            lease_seconds,
        };
        let (res, _): (Res<T>, _) = call_required(HostFn::Queues, &req, &[])?;
        Ok(res.messages)
    }

    pub fn ack(&self, id: &str, lease: &str) -> Result<QueueAckResult> {
        #[derive(Serialize)]
        #[serde(rename_all = "camelCase")]
        struct Req<'a> {
            op: &'static str,
            queue: &'a str,
            #[serde(skip_serializing_if = "Option::is_none")]
            database: Option<&'a str>,
            id: &'a str,
            lease: &'a str,
        }
        let req = Req {
            op: "ack",
            queue: &self.queue,
            database: self.database.as_deref(),
            id,
            lease,
        };
        let (res, _) = call_required(HostFn::Queues, &req, &[])?;
        Ok(res)
    }

    pub fn retry(
        &self,
        id: &str,
        lease: &str,
        delay_seconds: Option<f64>,
        error: Option<&str>,
    ) -> Result<QueueRetryResult> {
        #[derive(Serialize)]
        #[serde(rename_all = "camelCase")]
        struct Req<'a> {
            op: &'static str,
            queue: &'a str,
            #[serde(skip_serializing_if = "Option::is_none")]
            database: Option<&'a str>,
            id: &'a str,
            lease: &'a str,
            #[serde(skip_serializing_if = "Option::is_none")]
            delay_seconds: Option<f64>,
            #[serde(skip_serializing_if = "Option::is_none")]
            error: Option<&'a str>,
        }
        let req = Req {
            op: "retry",
            queue: &self.queue,
            database: self.database.as_deref(),
            id,
            lease,
            delay_seconds,
            error,
        };
        let (res, _) = call_required(HostFn::Queues, &req, &[])?;
        Ok(res)
    }

    pub fn dead_letter(
        &self,
        id: &str,
        lease: &str,
        reason: Option<&str>,
    ) -> Result<QueueDeadLetterResult> {
        #[derive(Serialize)]
        #[serde(rename_all = "camelCase")]
        struct Req<'a> {
            op: &'static str,
            queue: &'a str,
            #[serde(skip_serializing_if = "Option::is_none")]
            database: Option<&'a str>,
            id: &'a str,
            lease: &'a str,
            #[serde(skip_serializing_if = "Option::is_none")]
            reason: Option<&'a str>,
        }
        let req = Req {
            op: "deadLetter",
            queue: &self.queue,
            database: self.database.as_deref(),
            id,
            lease,
            reason,
        };
        let (res, _) = call_required(HostFn::Queues, &req, &[])?;
        Ok(res)
    }

    pub fn extend(&self, id: &str, lease: &str, lease_seconds: f64) -> Result<QueueExtendResult> {
        #[derive(Serialize)]
        #[serde(rename_all = "camelCase")]
        struct Req<'a> {
            op: &'static str,
            queue: &'a str,
            #[serde(skip_serializing_if = "Option::is_none")]
            database: Option<&'a str>,
            id: &'a str,
            lease: &'a str,
            lease_seconds: f64,
        }
        let req = Req {
            op: "extend",
            queue: &self.queue,
            database: self.database.as_deref(),
            id,
            lease,
            lease_seconds,
        };
        let (res, _) = call_required(HostFn::Queues, &req, &[])?;
        Ok(res)
    }
}
