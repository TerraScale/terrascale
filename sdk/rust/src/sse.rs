use bytes::{Buf, BytesMut};

const BOM: &[u8; 3] = b"\xEF\xBB\xBF";

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ServerSentEvent {
    pub id: Option<String>,
    pub event: String,
    pub data: String,
    pub retry: Option<u64>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct EventRef<'a> {
    pub id: Option<&'a str>,
    pub event: &'a str,
    pub data: &'a str,
    pub retry: Option<u64>,
}

#[cfg(test)]
impl EventRef<'_> {
    pub(crate) fn to_event(self) -> ServerSentEvent {
        ServerSentEvent {
            id: self.id.map(str::to_owned),
            event: self.event.to_owned(),
            data: self.data.to_owned(),
            retry: self.retry,
        }
    }
}

#[derive(Debug)]
pub struct SseParser {
    limit: usize,
    buffer: BytesMut,
    started: bool,
    pending_cr: bool,
    id: Option<String>,
    event: String,
    has_data: bool,
    data: String,
    retry: Option<u64>,
    overflowed: bool,
}

fn append_utf8(out: &mut String, bytes: &[u8]) {
    match std::str::from_utf8(bytes) {
        Ok(text) => out.push_str(text),
        Err(_) => out.push_str(&String::from_utf8_lossy(bytes)),
    }
}

fn assign(slot: &mut Option<String>, value: &[u8]) {
    match slot.as_mut() {
        Some(current) => {
            current.clear();
            append_utf8(current, value);
        }
        None => {
            let mut created = String::with_capacity(value.len());
            append_utf8(&mut created, value);
            *slot = Some(created);
        }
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
            id: None,
            event: String::new(),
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

    #[cfg(test)]
    pub fn push(&mut self, chunk: &[u8], events: &mut Vec<ServerSentEvent>) {
        self.push_each(chunk, |event| events.push(event.to_event()));
    }

    pub(crate) fn push_each<F: FnMut(EventRef<'_>)>(&mut self, chunk: &[u8], mut on_event: F) {
        if self.overflowed || chunk.is_empty() {
            return;
        }
        let mut input = chunk;
        if self.pending_cr {
            self.pending_cr = false;
            if let Some(rest) = input.strip_prefix(b"\n") {
                input = rest;
                if input.is_empty() {
                    return;
                }
            }
        }
        if !self.started {
            if self.buffer.is_empty() {
                if input.len() < BOM.len() && BOM.starts_with(input) {
                    self.buffer.extend_from_slice(input);
                    return;
                }
                self.started = true;
                if let Some(rest) = input.strip_prefix(BOM) {
                    input = rest;
                }
            } else {
                let need = BOM.len().saturating_sub(self.buffer.len());
                let take = need.min(input.len());
                self.buffer.extend_from_slice(input.get(..take).unwrap_or_default());
                input = input.get(take..).unwrap_or_default();
                if self.buffer.len() < BOM.len() && BOM.starts_with(&self.buffer) {
                    return;
                }
                self.started = true;
                if self.buffer.starts_with(BOM) {
                    self.buffer.advance(BOM.len());
                } else {
                    self.scan_buffer(&mut on_event);
                    if self.overflowed {
                        return;
                    }
                    if self.pending_cr {
                        if let Some(rest) = input.strip_prefix(b"\n") {
                            self.pending_cr = false;
                            input = rest;
                        } else if !input.is_empty() {
                            self.pending_cr = false;
                        }
                    }
                }
            }
        }
        if !self.buffer.is_empty() {
            if input.is_empty() {
                return;
            }
            match find_eol(input) {
                None => {
                    if self.buffer.len().saturating_add(input.len()).saturating_add(self.data.len()) > self.limit {
                        self.fail_overflow();
                        return;
                    }
                    self.buffer.extend_from_slice(input);
                    return;
                }
                Some(offset) => {
                    let mut next = offset + 1;
                    if input.get(offset) == Some(&b'\r') {
                        if next == input.len() {
                            self.pending_cr = true;
                        } else if input.get(next) == Some(&b'\n') {
                            next += 1;
                        }
                    }
                    let head = input.get(..offset).unwrap_or_default();
                    let mut line_buf = std::mem::take(&mut self.buffer);
                    line_buf.extend_from_slice(head);
                    self.line(&line_buf, &mut on_event);
                    line_buf.clear();
                    if self.overflowed {
                        return;
                    }
                    self.buffer = line_buf;
                    input = input.get(next..).unwrap_or_default();
                }
            }
        }
        let length = input.len();
        let mut start = 0;
        while let Some(offset) = input.get(start..).and_then(find_eol) {
            let end = start + offset;
            let mut next = end + 1;
            if input.get(end) == Some(&b'\r') {
                if next == length {
                    self.pending_cr = true;
                } else if input.get(next) == Some(&b'\n') {
                    next += 1;
                }
            }
            self.line(input.get(start..end).unwrap_or_default(), &mut on_event);
            if self.overflowed {
                return;
            }
            start = next;
        }
        if start < length {
            let rem = input.get(start..).unwrap_or_default();
            if rem.len().saturating_add(self.data.len()) > self.limit {
                self.fail_overflow();
                return;
            }
            self.buffer.extend_from_slice(rem);
        }
    }

    fn fail_overflow(&mut self) {
        self.overflowed = true;
        self.buffer.clear();
        self.data.clear();
        self.has_data = false;
        self.event.clear();
    }

    #[cfg(test)]
    pub fn flush(&mut self, events: &mut Vec<ServerSentEvent>) {
        self.flush_each(|event| events.push(event.to_event()));
    }

    pub(crate) fn flush_each<F: FnMut(EventRef<'_>)>(&mut self, mut on_event: F) {
        if self.overflowed {
            return;
        }
        if !self.started {
            self.started = true;
            if self.buffer.starts_with(BOM) {
                self.buffer.advance(BOM.len());
            }
            self.scan_buffer(&mut on_event);
            if self.overflowed {
                return;
            }
        }
        if !self.buffer.is_empty() {
            let rest = self.buffer.split();
            self.line(&rest, &mut on_event);
        }
        self.pending_cr = false;
    }

    fn scan_buffer<F: FnMut(EventRef<'_>)>(&mut self, on_event: &mut F) {
        let mut buffer = std::mem::take(&mut self.buffer);
        let bytes = &buffer[..];
        let length = bytes.len();
        let mut start = 0;
        while let Some(offset) = bytes.get(start..).and_then(find_eol) {
            let end = start + offset;
            let mut next = end + 1;
            if bytes.get(end) == Some(&b'\r') {
                if next == length {
                    self.pending_cr = true;
                } else if bytes.get(next) == Some(&b'\n') {
                    next += 1;
                }
            }
            self.line(bytes.get(start..end).unwrap_or_default(), on_event);
            if self.overflowed {
                return;
            }
            start = next;
        }
        let consumed = start.min(length);
        buffer.advance(consumed);
        self.buffer = buffer;
    }

    fn line<F: FnMut(EventRef<'_>)>(&mut self, line: &[u8], on_event: &mut F) {
        let Some(&first) = line.first() else {
            self.dispatch(on_event);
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
            b"event" => {
                self.event.clear();
                append_utf8(&mut self.event, value);
            }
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
        append_utf8(&mut self.data, value);
    }

    fn dispatch<F: FnMut(EventRef<'_>)>(&mut self, on_event: &mut F) {
        if self.has_data {
            let event = if self.event.is_empty() { "message" } else { self.event.as_str() };
            on_event(EventRef {
                id: self.id.as_deref(),
                event,
                data: self.data.as_str(),
                retry: self.retry,
            });
            self.data.clear();
            self.has_data = false;
        }
        self.event.clear();
    }
}
