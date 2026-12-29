use serde::de::DeserializeOwned;
use serde::{Deserialize, Serialize};
use serde_json::Value;

use crate::database::Database;
use crate::error::{ErrorKind, SdkError, SdkResult};
use crate::queue::check_resource_name;
use crate::transport::{Call, RequestOptions};
use crate::websocket::MAX_CHANNEL_FRAME_BYTES;

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct ChannelStats {
    pub name: String,
    pub subscribers: u64,
    pub present: u64,
    pub published: u64,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum ChannelEventOp {
    Subscribed,
    Unsubscribed,
    Broadcast,
    Presence,
    Error,
    #[serde(other)]
    Unknown,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ChannelEvent {
    pub op: ChannelEventOp,
    #[serde(default)]
    pub channel: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub event: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub data: Option<Value>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub code: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub message: Option<String>,
}

impl ChannelEvent {
    pub fn decode<T: DeserializeOwned>(&self) -> SdkResult<T> {
        let data = self.data.clone().unwrap_or(Value::Null);
        serde_json::from_value(data).map_err(|e| SdkError::parse_error(format!("Failed to decode channel event data: {e}")))
    }

    pub fn presence(&self) -> SdkResult<Vec<PresenceMember>> {
        match &self.data {
            None | Some(Value::Null) => Ok(Vec::new()),
            Some(_) => self.decode(),
        }
    }

    pub fn error(&self) -> Option<SdkError> {
        if self.op != ChannelEventOp::Error {
            return None;
        }
        let code = self.code.clone().filter(|c| !c.is_empty()).unwrap_or_else(|| "internal_error".to_owned());
        let message = self.message.clone().filter(|m| !m.is_empty()).unwrap_or_else(|| "Channel request failed.".to_owned());
        Some(SdkError::new(ErrorKind::Http, code, message, None))
    }
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PresenceMember {
    pub id: String,
    #[serde(default)]
    pub data: Value,
}

impl PresenceMember {
    pub fn decode<T: DeserializeOwned>(&self) -> SdkResult<T> {
        serde_json::from_value(self.data.clone()).map_err(|e| SdkError::parse_error(format!("Failed to decode presence data: {e}")))
    }
}

#[derive(Serialize)]
pub(crate) struct ChannelFrame<'a> {
    pub op: &'a str,
    pub channel: &'a str,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub event: Option<&'a str>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub data: Option<&'a Value>,
}

impl ChannelFrame<'_> {
    pub(crate) fn encode(&self) -> SdkResult<Vec<u8>> {
        let bytes = serde_json::to_vec(self).map_err(|e| SdkError::invalid_document(format!("Channel message could not be encoded as JSON: {e}")))?;
        if bytes.len() > MAX_CHANNEL_FRAME_BYTES {
            return Err(SdkError::validation_error("Channel messages must be at most 64 KiB."));
        }
        Ok(bytes)
    }
}

pub(crate) fn to_data<D: Serialize + ?Sized>(data: &D, what: &str) -> SdkResult<Value> {
    serde_json::to_value(data).map_err(|e| SdkError::invalid_document(format!("{what} could not be encoded as JSON: {e}")))
}

#[derive(Deserialize)]
struct ChannelList {
    #[serde(default)]
    channels: Vec<ChannelStats>,
}

impl Database {
    pub async fn list_channels(&self, options: Option<&RequestOptions>) -> SdkResult<Vec<ChannelStats>> {
        let list: ChannelList = self.transport().json(Call::get(self.path(&["channels"])?, options)).await?;
        Ok(list.channels)
    }

    pub async fn broadcast<D: Serialize + ?Sized>(&self, channel: &str, event: &str, data: &D, options: Option<&RequestOptions>) -> SdkResult<()> {
        check_resource_name("Channel", channel)?;
        if event.is_empty() {
            return Err(SdkError::validation_error("Broadcast requires an event name."));
        }
        let path = self.path(&["channels", channel, "broadcast"])?;
        let body = serde_json::json!({ "event": event, "data": to_data(data, "Broadcast data")? });
        let _: Value = self.transport().json(Call::post(path, options).json(&body)?).await?;
        Ok(())
    }
}
