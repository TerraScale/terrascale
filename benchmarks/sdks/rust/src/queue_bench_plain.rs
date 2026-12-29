use serde::{Deserialize, Serialize};
use std::time::Duration;

use crate::queue_bench::{QueueBenchEnv, QueuePayload};

#[derive(Deserialize)]
pub(crate) struct PlainDelivery {
    pub(crate) id: String,
    pub(crate) body: QueuePayload,
    pub(crate) lease: String,
}

#[derive(Deserialize)]
pub(crate) struct PlainReceiveResp {
    messages: Vec<PlainDelivery>,
}

#[derive(Serialize)]
pub(crate) struct PlainAckItem {
    pub(crate) id: String,
    pub(crate) lease: String,
}

#[derive(Deserialize)]
pub(crate) struct PlainAckBatchResp {
    pub(crate) lost: Vec<String>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct PlainStats {
    pub(crate) ready: i64,
    pub(crate) in_flight: i64,
    pub(crate) dead: i64,
    pub(crate) acknowledged: i64,
}

#[derive(Clone)]
pub(crate) struct PlainQueueClient {
    http: reqwest::Client,
    base_url: String,
    auth: String,
}

impl PlainQueueClient {
    pub(crate) fn new(env: &QueueBenchEnv, queue_name: &str) -> Result<Self, String> {
        let http = reqwest::Client::builder()
            .pool_max_idle_per_host(128)
            .pool_idle_timeout(Duration::from_secs(90))
            .tcp_nodelay(true)
            .http2_adaptive_window(true)
            .timeout(Duration::from_secs(30))
            .build()
            .map_err(|e| e.to_string())?;
        let mut base = env.url.trim_end_matches('/').to_string();
        if let Some(project) = &env.project_id {
            base.push_str("/projects/");
            base.push_str(project);
        }
        base.push_str("/databases/");
        base.push_str(&env.database);
        base.push_str("/queues/");
        base.push_str(queue_name);
        Ok(Self {
            http,
            base_url: base,
            auth: format!("Bearer {}", env.api_key),
        })
    }

    async fn post_bytes(&self, action: &str, body: Vec<u8>) -> Result<Vec<u8>, String> {
        let resp = self
            .http
            .post(format!("{}/{action}", self.base_url))
            .header("authorization", &self.auth)
            .header("content-type", "application/json")
            .header("accept", "application/json")
            .body(body)
            .send()
            .await
            .map_err(|e| e.to_string())?;
        let status = resp.status();
        let bytes = resp.bytes().await.map_err(|e| e.to_string())?;
        if !status.is_success() {
            return Err(format!(
                "{action} HTTP {}: {}",
                status.as_u16(),
                String::from_utf8_lossy(&bytes)
            ));
        }
        Ok(bytes.to_vec())
    }

    pub(crate) async fn stats(&self) -> Result<PlainStats, String> {
        let resp = self
            .http
            .get(&self.base_url)
            .header("authorization", &self.auth)
            .header("accept", "application/json")
            .send()
            .await
            .map_err(|e| e.to_string())?;
        let status = resp.status();
        let bytes = resp.bytes().await.map_err(|e| e.to_string())?;
        if !status.is_success() {
            return Err(format!(
                "stats HTTP {}: {}",
                status.as_u16(),
                String::from_utf8_lossy(&bytes)
            ));
        }
        serde_json::from_slice(&bytes).map_err(|e| e.to_string())
    }

    pub(crate) async fn send(&self, p: &QueuePayload) -> Result<(), String> {
        #[derive(Serialize)]
        struct Body<'a> {
            body: &'a QueuePayload,
        }
        let body = serde_json::to_vec(&Body { body: p }).map_err(|e| e.to_string())?;
        let _ = self.post_bytes("send", body).await?;
        Ok(())
    }

    pub(crate) async fn send_batch(&self, payloads: &[QueuePayload]) -> Result<(), String> {
        #[derive(Serialize)]
        struct Item<'a> {
            body: &'a QueuePayload,
        }
        #[derive(Serialize)]
        struct Req<'a> {
            messages: Vec<Item<'a>>,
        }
        #[derive(Deserialize)]
        struct Receipt {
            #[allow(dead_code)]
            id: String,
        }
        #[derive(Deserialize)]
        struct Resp {
            messages: Vec<Receipt>,
        }
        let req = Req {
            messages: payloads.iter().map(|body| Item { body }).collect(),
        };
        let body = serde_json::to_vec(&req).map_err(|e| e.to_string())?;
        let raw = self.post_bytes("batch", body).await?;
        let resp: Resp = serde_json::from_slice(&raw).map_err(|e| e.to_string())?;
        if resp.messages.len() != payloads.len() {
            return Err(format!(
                "batch returned {} receipts, want {}",
                resp.messages.len(),
                payloads.len()
            ));
        }
        Ok(())
    }

    pub(crate) async fn receive(&self, limit: u32, wait_ms: u64) -> Result<Vec<PlainDelivery>, String> {
        let body = if wait_ms > 0 {
            format!(r#"{{"limit":{limit},"waitMs":{wait_ms}}}"#).into_bytes()
        } else {
            format!(r#"{{"limit":{limit}}}"#).into_bytes()
        };
        let raw = self.post_bytes("receive", body).await?;
        let resp: PlainReceiveResp = serde_json::from_slice(&raw).map_err(|e| e.to_string())?;
        Ok(resp.messages)
    }

    pub(crate) async fn ack(&self, id: &str, lease: &str) -> Result<(), String> {
        #[derive(Serialize)]
        struct Req<'a> {
            id: &'a str,
            lease: &'a str,
        }
        let body = serde_json::to_vec(&Req { id, lease }).map_err(|e| e.to_string())?;
        let _ = self.post_bytes("ack", body).await?;
        Ok(())
    }

    pub(crate) async fn ack_batch(&self, items: &[PlainAckItem]) -> Result<PlainAckBatchResp, String> {
        #[derive(Serialize)]
        struct Req<'a> {
            messages: &'a [PlainAckItem],
        }
        let body = serde_json::to_vec(&Req { messages: items }).map_err(|e| e.to_string())?;
        let raw = self.post_bytes("ack/batch", body).await?;
        serde_json::from_slice(&raw).map_err(|e| e.to_string())
    }
}

