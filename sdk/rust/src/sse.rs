use bytes::{Buf, BytesMut};

const BOM: &[u8; 3] = b"\xEF\xBB\xBF";

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ServerSentEvent {
    pub id: Option<String>,
    pub event: String,
    pub data: String,
    pub retry: Option<u64>,
}

#[derive(Debug)]
pub struct SseParser {
    limit: usize,
    buffer: BytesMut,
    started: bool,
    pending_cr: bool,
    scanned: usize,
    id: Option<String>,
    event: Option<String>,
    has_data: bool,
    data: String,
    retry: Option<u64>,
    overflowed: bool,
}

fn decode(bytes: &[u8]) -> String {
    match std::str::from_utf8(bytes) {
        Ok(text) => text.to_owned(),
        Err(_) => String::from_utf8_lossy(bytes).into_owned(),
    }
}

fn assign(slot: &mut Option<String>, value: &[u8]) {
    match (slot.as_mut(), std::str::from_utf8(value)) {
        (Some(current), Ok(text)) => {
            current.clear();
            current.push_str(text);
        }
        _ => *slot = Some(decode(value)),
    }
}

const LOW: u64 = 0x0101_0101_0101_0101;
const HIGH: u64 = 0x8080_8080_8080_8080;

fn has_byte(word: u64, byte: u8) -> u64 {
    let mixed = word ^ (LOW * u64::from(byte));
    mixed.wrapping_sub(LOW) & !mixed & HIGH
}

pub(crate) fn find_eol(bytes: &[u8]) -> Option<usize> {
    let (chunks, remainder) = bytes.as_chunks::<8>();
    let mut offset = 0usize;
    for chunk in chunks {
        let word = u64::from_le_bytes(*chunk);
        let found = has_byte(word, b'\n') | has_byte(word, b'\r');
        if found != 0 {
            return Some(offset + (found.trailing_zeros() / 8) as usize);
        }
        offset += 8;
    }
    remainder.iter().position(|&b| b == b'\n' || b == b'\r').map(|index| offset + index)
}

fn parse_retry(value: &[u8]) -> Option<u64> {
    if value.is_empty() || !value.iter().all(u8::is_ascii_digit) {
        return None;
    }
    std::str::from_utf8(value).ok()?.parse().ok()
}

impl SseParser {
    pub fn with_limit(limit: usize) -> Self {
        Self {
            limit,
            buffer: BytesMut::new(),
            started: false,
            pending_cr: false,
            scanned: 0,
            id: None,
            event: None,
            has_data: false,
            data: String::new(),
            retry: None,
            overflowed: false,
        }
    }

    pub fn limit(&self) -> usize {
        self.limit
    }

    pub fn overflowed(&self) -> bool {
        self.overflowed
    }

    pub fn push(&mut self, chunk: &[u8], events: &mut Vec<ServerSentEvent>) {
        if self.overflowed {
            return;
        }
        let mut input = chunk;
        if input.is_empty() {
            return;
        }
        if self.pending_cr {
            self.pending_cr = false;
            if let Some(rest) = input.strip_prefix(b"\n") {
                input = rest;
            }
        }
        self.buffer.extend_from_slice(input);
        if !self.started {
            if self.buffer.len() < BOM.len() && BOM.starts_with(&self.buffer) {
                return;
            }
            self.started = true;
            if self.buffer.starts_with(BOM) {
                self.buffer.advance(BOM.len());
            }
        }
        self.scan(events);
        if self.buffer.len().saturating_add(self.data.len()) > self.limit {
            self.fail_overflow();
        }
    }

    fn fail_overflow(&mut self) {
        self.overflowed = true;
        self.scanned = 0;
        self.buffer.clear();
        self.data.clear();
        self.has_data = false;
        self.event = None;
    }

    pub fn flush(&mut self, events: &mut Vec<ServerSentEvent>) {
        if self.overflowed {
            return;
        }
        if !self.started {
            self.started = true;
            if self.buffer.starts_with(BOM) {
                self.buffer.advance(BOM.len());
            }
            self.scan(events);
        }
        if !self.buffer.is_empty() {
            let rest = self.buffer.split();
            self.scanned = 0;
            self.line(&rest, events);
        }
        self.pending_cr = false;
    }

    fn scan(&mut self, events: &mut Vec<ServerSentEvent>) {
        let mut buffer = std::mem::take(&mut self.buffer);
        let bytes = &buffer[..];
        let length = bytes.len();
        let mut start = 0;
        let mut from = self.scanned.min(length);
        while let Some(offset) = bytes.get(from..).and_then(find_eol) {
            let end = from + offset;
            let mut next = end + 1;
            if bytes.get(end) == Some(&b'\r') {
                if next == length {
                    self.pending_cr = true;
                } else if bytes.get(next) == Some(&b'\n') {
                    next += 1;
                }
            }
            self.line(bytes.get(start..end).unwrap_or_default(), events);
            if self.overflowed {
                return;
            }
            start = next;
            from = next;
        }
        let consumed = start.min(length);
        self.scanned = length - consumed;
        buffer.advance(consumed);
        self.buffer = buffer;
    }

    fn line(&mut self, line: &[u8], events: &mut Vec<ServerSentEvent>) {
        let Some(&first) = line.first() else {
            self.dispatch(events);
            return;
        };
        if first == b':' {
            return;
        }
        if let Some(value) = line.strip_prefix(b"data:") {
            self.append_data(value.strip_prefix(b" ").unwrap_or(value));
            return;
        }
        let colon = line.iter().position(|&b| b == b':');
        let (name, value) = match colon {
            Some(index) => (line.get(..index).unwrap_or_default(), line.get(index + 1..).unwrap_or_default()),
            None => (line, &[][..]),
        };
        let value = value.strip_prefix(b" ").unwrap_or(value);
        match name {
            b"data" => self.append_data(value),
            b"id" => {
                if !value.contains(&0) {
                    assign(&mut self.id, value);
                }
            }
            b"event" => assign(&mut self.event, value),
            b"retry" => {
                if let Some(retry) = parse_retry(value) {
                    self.retry = Some(retry);
                }
            }
            _ => {}
        }
    }

    fn append_data(&mut self, value: &[u8]) {
        if self.overflowed {
            return;
        }
        let extra = value.len().saturating_add(usize::from(self.has_data));
        if self.data.len().saturating_add(extra) > self.limit {
            self.fail_overflow();
            return;
        }
        if self.has_data {
            self.data.push('\n');
        } else {
            self.has_data = true;
        }
        match std::str::from_utf8(value) {
            Ok(text) => self.data.push_str(text),
            Err(_) => self.data.push_str(&String::from_utf8_lossy(value)),
        }
    }

    fn dispatch(&mut self, events: &mut Vec<ServerSentEvent>) {
        if self.has_data {
            let event = match self.event.take() {
                Some(name) if !name.is_empty() => name,
                _ => String::from("message"),
            };
            events.push(ServerSentEvent {
                id: self.id.clone(),
                event,
                data: std::mem::take(&mut self.data),
                retry: self.retry,
            });
            self.has_data = false;
        }
        self.event = None;
    }
}
