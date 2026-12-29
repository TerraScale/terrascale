use reqwest::header::HeaderName;
use reqwest::StatusCode;
use std::sync::Arc;
use tokio::io::{AsyncReadExt, AsyncWriteExt, BufReader, ReadHalf, WriteHalf};

use crate::error::{ErrorKind, SdkError, SdkResult};
use crate::handler::Reply;
use crate::transport::{Call, Transport};
use crate::ulid::random_u64;

pub const MAX_CHANNEL_FRAME_BYTES: usize = 64 * 1024;
const MAX_MESSAGE_BYTES: u64 = 1 << 20;
const WS_GUID: &str = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
pub(crate) const OP_TEXT: u8 = 0x1;
pub(crate) const OP_PING: u8 = 0x9;
const OP_CONTINUATION: u8 = 0x0;
const OP_BINARY: u8 = 0x2;
const OP_CLOSE: u8 = 0x8;
const OP_PONG: u8 = 0xA;

type Upgraded = reqwest::Upgraded;

pub(crate) struct WsReader {
    inner: BufReader<ReadHalf<Upgraded>>,
    writer: Arc<WsWriter>,
}

pub(crate) struct WsWriter {
    inner: tokio::sync::Mutex<Option<WriteHalf<Upgraded>>>,
}

fn protocol(message: &str) -> SdkError {
    SdkError::network(format!("WebSocket protocol error: {message}"))
}

pub(crate) async fn dial(transport: &Transport, path: String) -> SdkResult<(WsReader, Arc<WsWriter>)> {
    let key = base64_std(&random_key());
    let call = Call::get(path, None)
        .upgrade()
        .allow(&[101])
        .header(HeaderName::from_static("connection"), Some("Upgrade"))?
        .header(HeaderName::from_static("upgrade"), Some("websocket"))?
        .header(HeaderName::from_static("sec-websocket-version"), Some("13"))?
        .header(HeaderName::from_static("sec-websocket-key"), Some(&key))?;
    let reply = transport.stream(call).await?;
    let status = reply.status();
    if status != StatusCode::SWITCHING_PROTOCOLS {
        return Err(SdkError::new(
            ErrorKind::Network,
            "network_error",
            "The server did not upgrade the connection to a WebSocket.",
            Some(status.as_u16()),
        ));
    }
    let accept = reply.headers().get("sec-websocket-accept").and_then(|v| v.to_str().ok()).unwrap_or_default();
    if accept != accept_key(&key) {
        return Err(protocol("the server returned an invalid accept key"));
    }
    let upgraded = match reply {
        Reply::Http(response) => response.upgrade().await.map_err(|e| SdkError::from_reqwest(&e))?,
        Reply::Custom(_) => return Err(SdkError::invalid_request("Custom HTTP handlers do not support WebSocket upgrades.")),
    };
    let (read, write) = tokio::io::split(upgraded);
    let writer = Arc::new(WsWriter { inner: tokio::sync::Mutex::new(Some(write)) });
    Ok((WsReader { inner: BufReader::with_capacity(16 * 1024, read), writer: writer.clone() }, writer))
}

fn random_key() -> [u8; 16] {
    let mut key = [0u8; 16];
    let words = [random_u64().to_le_bytes(), random_u64().to_le_bytes()];
    for (slot, byte) in key.iter_mut().zip(words.iter().flatten()) {
        *slot = *byte;
    }
    key
}

pub(crate) fn accept_key(key: &str) -> String {
    let mut input = String::with_capacity(key.len() + WS_GUID.len());
    input.push_str(key);
    input.push_str(WS_GUID);
    base64_std(&sha1(input.as_bytes()))
}

impl WsWriter {
    pub(crate) async fn send(&self, op: u8, payload: &[u8]) -> SdkResult<()> {
        let mut frame = Vec::with_capacity(payload.len() + 14);
        frame.push(0x80 | op);
        let len = payload.len();
        if len < 126 {
            frame.push(0x80 | len as u8);
        } else if let Ok(short) = u16::try_from(len) {
            frame.push(0x80 | 126);
            frame.extend_from_slice(&short.to_be_bytes());
        } else {
            frame.push(0x80 | 127);
            frame.extend_from_slice(&(len as u64).to_be_bytes());
        }
        let mask = (random_u64() as u32).to_be_bytes();
        frame.extend_from_slice(&mask);
        frame.extend(payload.iter().zip(mask.iter().cycle()).map(|(b, m)| b ^ m));
        let mut guard = self.inner.lock().await;
        let Some(writer) = guard.as_mut() else {
            return Err(SdkError::network("the WebSocket is closed"));
        };
        let written = async {
            writer.write_all(&frame).await?;
            writer.flush().await
        }
        .await;
        if let Err(error) = written {
            *guard = None;
            return Err(SdkError::network(error));
        }
        Ok(())
    }

    pub(crate) async fn close(&self) {
        let _ = self.send(OP_CLOSE, &[0x03, 0xE8]).await;
        let mut guard = self.inner.lock().await;
        if let Some(mut writer) = guard.take() {
            let _ = writer.shutdown().await;
        }
    }
}

impl WsReader {
    pub(crate) async fn message(&mut self) -> SdkResult<Vec<u8>> {
        let mut message: Vec<u8> = Vec::new();
        let mut fragmented = false;
        loop {
            let (fin, op, payload) = self.frame().await?;
            match op {
                OP_PING => {
                    self.writer.send(OP_PONG, &payload).await?;
                    continue;
                }
                OP_PONG => continue,
                OP_CLOSE => {
                    let code = payload.get(..2).unwrap_or_default().to_vec();
                    let _ = self.writer.send(OP_CLOSE, &code).await;
                    return Err(SdkError::network("the server closed the WebSocket"));
                }
                OP_TEXT | OP_BINARY => {
                    if fragmented {
                        return Err(protocol("unexpected data frame"));
                    }
                    message = payload;
                    fragmented = !fin;
                }
                OP_CONTINUATION => {
                    if !fragmented {
                        return Err(protocol("unexpected continuation frame"));
                    }
                    if (message.len() + payload.len()) as u64 > MAX_MESSAGE_BYTES {
                        return Err(protocol("message too large"));
                    }
                    message.extend_from_slice(&payload);
                    fragmented = !fin;
                }
                _ => return Err(protocol("unknown opcode")),
            }
            if !fragmented {
                return Ok(message);
            }
        }
    }

    async fn frame(&mut self) -> SdkResult<(bool, u8, Vec<u8>)> {
        let io = |e: std::io::Error| SdkError::network(e);
        let mut head = [0u8; 2];
        self.inner.read_exact(&mut head).await.map_err(io)?;
        let [first, second] = head;
        if first & 0x70 != 0 {
            return Err(protocol("reserved bits set"));
        }
        let fin = first & 0x80 != 0;
        let op = first & 0x0F;
        let masked = second & 0x80 != 0;
        let mut len = u64::from(second & 0x7F);
        if len == 126 {
            let mut ext = [0u8; 2];
            self.inner.read_exact(&mut ext).await.map_err(io)?;
            len = u64::from(u16::from_be_bytes(ext));
        } else if len == 127 {
            let mut ext = [0u8; 8];
            self.inner.read_exact(&mut ext).await.map_err(io)?;
            len = u64::from_be_bytes(ext);
        }
        if len > MAX_MESSAGE_BYTES {
            return Err(protocol("message too large"));
        }
        let mut mask = [0u8; 4];
        if masked {
            self.inner.read_exact(&mut mask).await.map_err(io)?;
        }
        let size = usize::try_from(len).map_err(|_| protocol("message too large"))?;
        let mut payload = vec![0u8; size];
        self.inner.read_exact(&mut payload).await.map_err(io)?;
        if masked {
            for (byte, m) in payload.iter_mut().zip(mask.iter().cycle()) {
                *byte ^= m;
            }
        }
        Ok((fin, op, payload))
    }
}

pub(crate) fn base64_std(bytes: &[u8]) -> String {
    const TABLE: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    let mut out = String::with_capacity(bytes.len().div_ceil(3) * 4);
    for chunk in bytes.chunks(3) {
        let b0 = u32::from(chunk.first().copied().unwrap_or(0));
        let b1 = u32::from(chunk.get(1).copied().unwrap_or(0));
        let b2 = u32::from(chunk.get(2).copied().unwrap_or(0));
        let n = (b0 << 16) | (b1 << 8) | b2;
        let symbols = [(n >> 18) & 63, (n >> 12) & 63, (n >> 6) & 63, n & 63];
        for (index, symbol) in symbols.iter().enumerate() {
            if index <= chunk.len() {
                out.push(char::from(TABLE.get(*symbol as usize).copied().unwrap_or(b'A')));
            } else {
                out.push('=');
            }
        }
    }
    out
}

pub(crate) fn sha1(data: &[u8]) -> [u8; 20] {
    let mut h: [u32; 5] = [0x6745_2301, 0xEFCD_AB89, 0x98BA_DCFE, 0x1032_5476, 0xC3D2_E1F0];
    let mut message = data.to_vec();
    let bit_len = (data.len() as u64).wrapping_mul(8);
    message.push(0x80);
    while message.len() % 64 != 56 {
        message.push(0);
    }
    message.extend_from_slice(&bit_len.to_be_bytes());
    for block in message.as_chunks::<64>().0 {
        let mut w = [0u32; 80];
        for (slot, word) in w.iter_mut().zip(block.as_chunks::<4>().0) {
            *slot = u32::from_be_bytes(*word);
        }
        for i in 16..80 {
            let value = w.get(i - 3).copied().unwrap_or(0) ^ w.get(i - 8).copied().unwrap_or(0) ^ w.get(i - 14).copied().unwrap_or(0) ^ w.get(i - 16).copied().unwrap_or(0);
            if let Some(slot) = w.get_mut(i) {
                *slot = value.rotate_left(1);
            }
        }
        let [mut a, mut b, mut c, mut d, mut e] = h;
        for (i, word) in w.iter().enumerate() {
            let (f, k) = match i {
                0..=19 => ((b & c) | (!b & d), 0x5A82_7999),
                20..=39 => (b ^ c ^ d, 0x6ED9_EBA1),
                40..=59 => ((b & c) | (b & d) | (c & d), 0x8F1B_BCDC),
                _ => (b ^ c ^ d, 0xCA62_C1D6),
            };
            let temp = a.rotate_left(5).wrapping_add(f).wrapping_add(e).wrapping_add(k).wrapping_add(*word);
            e = d;
            d = c;
            c = b.rotate_left(30);
            b = a;
            a = temp;
        }
        for (slot, value) in h.iter_mut().zip([a, b, c, d, e]) {
            *slot = slot.wrapping_add(value);
        }
    }
    let mut out = [0u8; 20];
    for (chunk, word) in out.as_chunks_mut::<4>().0.iter_mut().zip(h) {
        *chunk = word.to_be_bytes();
    }
    out
}
