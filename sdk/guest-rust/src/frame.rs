use serde::de::DeserializeOwned;
use serde::{Deserialize, Serialize};

use crate::error::{Error, Result};

pub const ABI_VERSION: u8 = 2;
pub const HEADER_SIZE: usize = 8;
pub const MAX_META_BYTES: usize = 1024 * 1024;
pub const MAX_ERROR_TEXT: usize = 4096;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
#[repr(u8)]
pub enum Format {
    #[default]
    Json = 1,
    MessagePack = 2,
}

impl Format {
    pub const fn from_byte(byte: u8) -> Option<Self> {
        match byte {
            1 => Some(Self::Json),
            2 => Some(Self::MessagePack),
            _ => None,
        }
    }

    pub const fn as_byte(self) -> u8 {
        self as u8
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Frame {
    pub format: Format,
    pub meta: Vec<u8>,
    pub body: Vec<u8>,
}

impl Frame {
    pub fn new(format: Format, meta: Vec<u8>, body: Vec<u8>) -> Result<Self> {
        if meta.is_empty() {
            return Err(Error::Frame("frame meta must not be empty".to_owned()));
        }
        if meta.len() > MAX_META_BYTES {
            return Err(Error::Frame("frame meta exceeds the 1 MiB limit".to_owned()));
        }
        Ok(Self { format, meta, body })
    }

    pub fn from_meta<T: Serialize>(format: Format, meta: &T, body: Vec<u8>) -> Result<Self> {
        let encoded = encode_value(format, meta)?;
        Self::new(format, encoded, body)
    }

    pub fn decode_meta<T: DeserializeOwned>(&self) -> Result<T> {
        decode_value(self.format, &self.meta)
    }

    pub fn decode(bytes: &[u8]) -> Result<Self> {
        if bytes.len() < HEADER_SIZE {
            return Err(Error::Frame("frame is shorter than 8 bytes".to_owned()));
        }
        let format = Format::from_byte(bytes[0])
            .ok_or_else(|| Error::Frame("unsupported frame format".to_owned()))?;
        if (bytes[1] | bytes[2] | bytes[3]) != 0 {
            return Err(Error::Frame("reserved header bytes must be zero".to_owned()));
        }
        let len_bytes = [bytes[4], bytes[5], bytes[6], bytes[7]];
        let meta_len = u32::from_le_bytes(len_bytes) as usize;
        if meta_len == 0 {
            return Err(Error::Frame("frame meta must not be empty".to_owned()));
        }
        if meta_len > MAX_META_BYTES {
            return Err(Error::Frame("frame meta exceeds the 1 MiB limit".to_owned()));
        }
        let remaining = bytes.len() - HEADER_SIZE;
        if meta_len > remaining {
            return Err(Error::Frame("frame meta length exceeds frame length".to_owned()));
        }
        let meta_end = HEADER_SIZE + meta_len;
        Ok(Self {
            format,
            meta: bytes[HEADER_SIZE..meta_end].to_vec(),
            body: bytes[meta_end..].to_vec(),
        })
    }

    pub fn encode(&self) -> Result<Vec<u8>> {
        if self.meta.is_empty() {
            return Err(Error::Frame("frame meta must not be empty".to_owned()));
        }
        if self.meta.len() > MAX_META_BYTES {
            return Err(Error::Frame("frame meta exceeds the 1 MiB limit".to_owned()));
        }
        let meta_len = u32::try_from(self.meta.len())
            .map_err(|_| Error::Frame("frame meta length overflows u32".to_owned()))?;
        let mut out = Vec::with_capacity(HEADER_SIZE + self.meta.len() + self.body.len());
        out.push(self.format.as_byte());
        out.extend_from_slice(&[0u8; 3]);
        out.extend_from_slice(&meta_len.to_le_bytes());
        out.extend_from_slice(&self.meta);
        out.extend_from_slice(&self.body);
        Ok(out)
    }
}

pub fn encode_value<T: Serialize>(format: Format, value: &T) -> Result<Vec<u8>> {
    match format {
        Format::Json => Ok(serde_json::to_vec(value)?),
        Format::MessagePack => Ok(rmp_serde::encode::to_vec_named(value)?),
    }
}

pub fn decode_value<T: DeserializeOwned>(format: Format, bytes: &[u8]) -> Result<T> {
    match format {
        Format::Json => Ok(serde_json::from_slice(bytes)?),
        Format::MessagePack => Ok(rmp_serde::decode::from_slice(bytes)?),
    }
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HostErrorPayload {
    pub code: String,
    pub message: String,
    #[serde(default)]
    pub retryable: bool,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HostEnvelope<T> {
    pub ok: bool,
    pub result: Option<T>,
    pub error: Option<HostErrorPayload>,
}

pub fn decode_host_envelope<T: DeserializeOwned>(frame: &Frame) -> Result<Option<T>> {
    let env: HostEnvelope<T> = frame.decode_meta()?;
    if env.ok {
        return Ok(env.result);
    }
    match env.error {
        Some(err) => Err(Error::from_host(err.code, err.message, err.retryable)),
        None => Err(Error::internal("host call failed without an error payload")),
    }
}

pub fn truncate_utf8_slice(input: &str, max_bytes: usize) -> &str {
    if input.len() <= max_bytes {
        return input;
    }
    let mut end = max_bytes;
    while end > 0 && !input.is_char_boundary(end) {
        end -= 1;
    }
    &input[..end]
}

pub fn truncate_utf8(input: &str, max_bytes: usize) -> String {
    truncate_utf8_slice(input, max_bytes).to_owned()
}
