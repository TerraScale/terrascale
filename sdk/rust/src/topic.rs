use serde::{Deserialize, Serialize};
use serde_json::Value;

use crate::database::Database;
use crate::error::{SdkError, SdkResult};
use crate::queue::{check_resource_name, encode_message, write_message_into, QueueMessage, QueueStats, SendOptions};
use crate::transport::{Call, RequestOptions};

pub const MAX_TOPIC_BATCH_MESSAGES: usize = 100;

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
pub struct TopicSubscriber {
    pub queue: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub filter: Option<Value>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
pub struct QueueTopic {
    pub topic: String,
    #[serde(default)]
    pub queues: Vec<TopicSubscriber>,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct TopicDelivery {
    pub queue: String,
    pub id: String,
    #[serde(default)]
    pub duplicate: bool,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct TopicPublished {
    #[serde(default)]
    pub queues: Vec<TopicDelivery>,
}

#[derive(Deserialize)]
struct TopicList {
    #[serde(default)]
    topics: Vec<QueueTopic>,
}

#[derive(Deserialize)]
struct PublishedList {
    #[serde(default)]
    messages: Vec<TopicPublished>,
}

#[derive(Debug, Clone)]
pub struct Topic {
    database: Database,
    name: String,
}

impl Database {
    pub fn topic(&self, name: &str) -> Topic {
        Topic { database: self.clone(), name: name.to_owned() }
    }

    pub async fn list_topics(&self, options: Option<&RequestOptions>) -> SdkResult<Vec<QueueTopic>> {
        let list: TopicList = self.transport().json(Call::get(self.path(&["topics"])?, options)).await?;
        Ok(list.topics)
    }
}

impl Topic {
    pub fn name(&self) -> &str {
        &self.name
    }

    fn path(&self, parts: &[&str]) -> SdkResult<String> {
        check_resource_name("Topic", &self.name)?;
        let mut all = vec!["topics", self.name.as_str()];
        all.extend_from_slice(parts);
        self.database.path(&all)
    }

    pub async fn get(&self, options: Option<&RequestOptions>) -> SdkResult<QueueTopic> {
        self.database.transport().json(Call::get(self.path(&[])?, options)).await
    }

    pub async fn publish<B: Serialize + ?Sized>(&self, body: &B, send: Option<&SendOptions>, options: Option<&RequestOptions>) -> SdkResult<TopicPublished> {
        let path = self.path(&["publish"])?;
        let message = encode_message(body, send.unwrap_or(&SendOptions::default()))?;
        self.database.transport().json(Call::post(path, options).json(&message)?).await
    }

    pub async fn publish_batch<B: Serialize>(&self, messages: &[QueueMessage<B>], options: Option<&RequestOptions>) -> SdkResult<Vec<TopicPublished>> {
        let path = self.path(&["batch"])?;
        if messages.is_empty() || messages.len() > MAX_TOPIC_BATCH_MESSAGES {
            return Err(SdkError::validation_error(format!("A topic batch must contain 1 to {MAX_TOPIC_BATCH_MESSAGES} messages.")));
        }
        let mut encoded = Vec::with_capacity(messages.len().saturating_mul(288).saturating_add(16));
        encoded.extend_from_slice(br#"{"messages":["#);
        for (index, message) in messages.iter().enumerate() {
            if index > 0 {
                encoded.push(b',');
            }
            write_message_into(&mut encoded, &message.body, &message.options)?;
        }
        encoded.extend_from_slice(b"]}");
        let list: PublishedList = self.database.transport().json(Call::post(path, options).json_bytes(encoded)).await?;
        Ok(list.messages)
    }

    pub async fn subscribe(&self, queue: &str, filter: Option<&Value>, options: Option<&RequestOptions>) -> SdkResult<QueueStats> {
        check_resource_name("Queue", queue)?;
        let body = filter.map_or_else(|| serde_json::json!({}), |wanted| serde_json::json!({ "filter": wanted }));
        self.database.transport().json(Call::new(reqwest::Method::PUT, self.path(&["queues", queue])?, options).idempotent(true).json(&body)?).await
    }

    pub async fn unsubscribe(&self, queue: &str, options: Option<&RequestOptions>) -> SdkResult<QueueStats> {
        check_resource_name("Queue", queue)?;
        self.database.transport().json(Call::delete(self.path(&["queues", queue])?, options)).await
    }
}
