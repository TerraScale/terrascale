use serde::Deserialize;
use std::borrow::Cow;

use super::wire::{Deltas, LiveWatermark, WireDelta, WireFrame};
use crate::text::Text;

const MAX_DEPTH: u32 = 128;

struct Cursor<'a> {
    text: &'a str,
    at: usize,
}

impl<'a> Cursor<'a> {
    fn peek(&self) -> Option<u8> {
        self.text.as_bytes().get(self.at).copied()
    }

    fn ws(&mut self) {
        while let Some(b' ' | b'\n' | b'\t' | b'\r') = self.peek() {
            self.at += 1;
        }
    }

    fn eat(&mut self, byte: u8) -> Option<()> {
        self.ws();
        (self.peek()? == byte).then(|| self.at += 1)
    }

    fn literal(&mut self, word: &[u8]) -> Option<()> {
        let end = self.at.checked_add(word.len())?;
        (self.text.as_bytes().get(self.at..end)? == word).then(|| self.at = end)
    }

    fn string(&mut self) -> Option<(usize, usize, bool)> {
        self.eat(b'"')?;
        let bytes = self.text.as_bytes();
        let start = self.at;
        let mut escaped = false;
        loop {
            while let Some(&byte) = bytes.get(self.at) {
                if byte == b'"' || byte == b'\\' || byte < 0x20 {
                    break;
                }
                self.at += 1;
            }
            match bytes.get(self.at)? {
                b'"' => {
                    let end = self.at;
                    self.at += 1;
                    return Some((start, end, escaped));
                }
                b'\\' => {
                    escaped = true;
                    match bytes.get(self.at + 1)? {
                        b'"' | b'\\' | b'/' | b'b' | b'f' | b'n' | b'r' | b't' => self.at += 2,
                        b'u' => {
                            let hex = bytes.get(self.at + 2..self.at + 6)?;
                            if !hex.iter().all(u8::is_ascii_hexdigit) {
                                return None;
                            }
                            self.at += 6;
                        }
                        _ => return None,
                    }
                }
                _ => return None,
            }
        }
    }

    fn digits(&mut self) -> Option<()> {
        let start = self.at;
        while self.peek().is_some_and(|b| b.is_ascii_digit()) {
            self.at += 1;
        }
        (self.at > start).then_some(())
    }

    fn number(&mut self) -> Option<()> {
        if self.peek() == Some(b'-') {
            self.at += 1;
        }
        match self.peek()? {
            b'0' => self.at += 1,
            b'1'..=b'9' => self.digits()?,
            _ => return None,
        }
        if self.peek() == Some(b'.') {
            self.at += 1;
            self.digits()?;
        }
        if let Some(b'e' | b'E') = self.peek() {
            self.at += 1;
            if let Some(b'+' | b'-') = self.peek() {
                self.at += 1;
            }
            self.digits()?;
        }
        Some(())
    }

    fn skip(&mut self, depth: u32) -> Option<()> {
        self.ws();
        match self.peek()? {
            b'{' => self.container(depth, b'}', true),
            b'[' => self.container(depth, b']', false),
            b'"' => self.string().map(|_| ()),
            b't' => self.literal(b"true"),
            b'f' => self.literal(b"false"),
            b'n' => self.literal(b"null"),
            _ => self.number(),
        }
    }

    fn container(&mut self, depth: u32, close: u8, keyed: bool) -> Option<()> {
        if depth >= MAX_DEPTH {
            return None;
        }
        self.at += 1;
        self.ws();
        if self.peek()? == close {
            self.at += 1;
            return Some(());
        }
        loop {
            if keyed {
                self.string()?;
                self.eat(b':')?;
            }
            self.skip(depth + 1)?;
            self.ws();
            match self.peek()? {
                b',' => self.at += 1,
                byte if byte == close => {
                    self.at += 1;
                    return Some(());
                }
                _ => return None,
            }
            self.ws();
        }
    }

    fn span(&mut self) -> Option<&'a str> {
        self.ws();
        let start = self.at;
        self.skip(0)?;
        self.text.get(start..self.at)
    }

    fn typed<T: Deserialize<'a>>(&mut self) -> Option<T> {
        let rest = self.text.get(self.at..)?;
        let mut stream = serde_json::Deserializer::from_str(rest).into_iter::<T>();
        let value = stream.next()?.ok()?;
        self.at += stream.byte_offset();
        Some(value)
    }

    fn key(&mut self) -> Option<Text<'a>> {
        let (start, end, escaped) = self.string()?;
        if escaped {
            let quoted = self.text.get(start.checked_sub(1)?..end + 1)?;
            return serde_json::from_str::<Text<'a>>(quoted).ok();
        }
        self.text.get(start..end).map(|key| Text(Cow::Borrowed(key)))
    }

    fn members<F: FnMut(&mut Self, Text<'a>) -> Option<()>>(&mut self, mut member: F) -> Option<()> {
        self.eat(b'{')?;
        self.ws();
        if self.peek()? == b'}' {
            self.at += 1;
            return Some(());
        }
        loop {
            self.ws();
            let key = self.key()?;
            self.eat(b':')?;
            member(self, key)?;
            self.ws();
            match self.peek()? {
                b',' => self.at += 1,
                b'}' => {
                    self.at += 1;
                    return Some(());
                }
                _ => return None,
            }
        }
    }
}

fn once<T>(slot: &mut Option<T>, value: T) -> Option<()> {
    match slot {
        Some(_) => None,
        None => {
            *slot = Some(value);
            Some(())
        }
    }
}

fn delta<'a>(cursor: &mut Cursor<'a>) -> Option<WireDelta<'a>> {
    let mut out = WireDelta::default();
    let mut seen = 0u16;
    cursor.members(|cursor, key| {
        let bit = match key.as_str() {
            "d" => 1,
            "reset" => 2,
            "total" => 4,
            "rm" => 8,
            "put" => 16,
            "chg" => 32,
            "mv" => 64,
            "agg" => 128,
            _ => return cursor.skip(0),
        };
        if seen & bit != 0 {
            return None;
        }
        seen |= bit;
        match bit {
            1 => out.d = cursor.typed()?,
            2 => out.reset = cursor.typed()?,
            4 => out.total = Some(cursor.typed()?),
            8 => out.rm = cursor.typed()?,
            16 => out.put = cursor.typed()?,
            32 => out.chg = cursor.typed()?,
            64 => out.mv = cursor.typed()?,
            _ => {
                let span = cursor.span()?;
                out.agg = match span.as_bytes().first()? {
                    b'[' => Some(span),
                    b'n' => None,
                    _ => return None,
                };
            }
        }
        Some(())
    })?;
    Some(out)
}

pub(crate) fn parse_fast(data: &str) -> Option<WireFrame<'_>> {
    let mut cursor = Cursor { text: data, at: 0 };
    let mut watermark: Option<LiveWatermark> = None;
    let mut queries: Option<Deltas<'_>> = None;
    cursor.members(|cursor, key| match key.as_str() {
        "w" => once(&mut watermark, cursor.typed()?),
        "q" => {
            cursor.ws();
            if cursor.peek()? == b'n' {
                cursor.literal(b"null")?;
                return once(&mut queries, Vec::new());
            }
            let mut entries = Vec::with_capacity(1);
            cursor.members(|cursor, name| {
                cursor.ws();
                if cursor.peek()? != b'{' {
                    return None;
                }
                entries.push((name, Some(delta(cursor)?)));
                Some(())
            })?;
            once(&mut queries, entries)
        }
        _ => cursor.skip(0),
    })?;
    cursor.ws();
    if cursor.at != data.len() {
        return None;
    }
    Some(WireFrame { w: watermark?, q: queries.unwrap_or_default() })
}
