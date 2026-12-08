use serde::de::{Error, IgnoredAny, MapAccess, SeqAccess, Visitor};
use serde::{Deserialize, Deserializer, Serialize};
use serde_json::value::RawValue;
use serde_json::{Map, Value};
use sha2::{Digest, Sha256};
use std::borrow::Cow;
use std::collections::HashMap;
use std::fmt;
use std::marker::PhantomData;

use crate::text::Text;

#[non_exhaustive]
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
pub struct LiveWatermark {
    pub e: i64,
    pub n: String,
    pub s: i64,
    pub vv: HashMap<String, Value>,
}

impl LiveWatermark {
    pub fn covers(&self, origin_node: &str, seq: u64) -> bool {
        match self.vv.get(origin_node) {
            Some(value) => match value.as_u64() {
                Some(reached) => reached >= seq,
                None => value.as_f64().is_some_and(|f| f.is_finite() && f.trunc() >= seq as f64),
            },
            None => false,
        }
    }
}

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct WireRow<'a> {
    #[serde(borrow)]
    pub id: Text<'a>,
    #[serde(borrow)]
    pub h: Text<'a>,
    pub created_at: String,
    pub updated_at: String,
    #[serde(borrow, deserialize_with = "object")]
    pub data: &'a RawValue,
}

impl WireRow<'_> {
    pub fn data(&self) -> Option<Value> {
        serde_json::from_str::<Map<String, Value>>(self.data.get()).ok().map(Value::Object)
    }
}

#[derive(Debug, Clone, PartialEq)]
pub(crate) enum FieldOp<'a> {
    Set(Vec<Cow<'a, str>>, Value),
    Unset(Vec<Cow<'a, str>>),
    Invalid,
}

const MAX_FIELD_OP_DEPTH: usize = 64;

impl<'a> FieldOp<'a> {
    fn of(kind: &str, path: Vec<Cow<'a, str>>, value: Option<Value>) -> Self {
        if path.is_empty() || path.len() > MAX_FIELD_OP_DEPTH {
            return Self::Invalid;
        }
        match (kind, value) {
            ("=", Some(value)) => Self::Set(path, value),
            ("-", _) => Self::Unset(path),
            _ => Self::Invalid,
        }
    }

    fn path(&self) -> &[Cow<'a, str>] {
        match self {
            Self::Set(path, _) | Self::Unset(path) => path,
            Self::Invalid => &[],
        }
    }
}

struct OpVisitor<'a>(PhantomData<&'a ()>);

impl<'de: 'a, 'a> Visitor<'de> for OpVisitor<'a> {
    type Value = FieldOp<'a>;

    fn expecting(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str("a field operation array")
    }

    fn visit_seq<A: SeqAccess<'de>>(self, mut seq: A) -> Result<Self::Value, A::Error> {
        let Some(kind) = seq.next_element::<Text<'de>>()? else {
            return Ok(FieldOp::Invalid);
        };
        let Some(path) = seq.next_element::<Vec<Text<'de>>>()? else {
            return Ok(FieldOp::Invalid);
        };
        let value = if kind.as_str() == "=" { seq.next_element::<Value>()? } else { None };
        while seq.next_element::<IgnoredAny>()?.is_some() {}
        Ok(FieldOp::of(kind.as_str(), path.into_iter().map(|segment| segment.0).collect(), value))
    }
}

impl<'de: 'a, 'a> Deserialize<'de> for FieldOp<'a> {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        deserializer.deserialize_seq(OpVisitor(PhantomData))
    }
}

#[derive(Debug, Clone, PartialEq, Deserialize)]
pub(crate) struct WireChange<'a>(#[serde(borrow)] pub Text<'a>, #[serde(borrow)] pub Text<'a>, #[serde(borrow)] pub Vec<FieldOp<'a>>);

#[derive(Debug, Clone, PartialEq, Deserialize)]
pub(crate) struct WireMove<'a>(#[serde(borrow)] pub Text<'a>, #[serde(borrow)] pub Option<Text<'a>>);

fn object<'de, D: Deserializer<'de>>(deserializer: D) -> Result<&'de RawValue, D::Error> {
    let raw = <&'de RawValue>::deserialize(deserializer)?;
    if raw.get().starts_with('{') {
        Ok(raw)
    } else {
        Err(D::Error::custom("expected an object"))
    }
}

fn present<'de, D: Deserializer<'de>>(deserializer: D) -> Result<Option<&'de RawValue>, D::Error> {
    <&'de RawValue>::deserialize(deserializer).map(Some)
}

fn array<'de, D: Deserializer<'de>>(deserializer: D) -> Result<Option<&'de str>, D::Error> {
    let raw = <&'de RawValue>::deserialize(deserializer)?;
    match raw.get() {
        "null" => Ok(None),
        text if text.starts_with('[') => Ok(Some(text)),
        _ => Err(D::Error::custom("expected an array")),
    }
}

#[derive(Debug, Clone, Default, Deserialize)]
pub(crate) struct WireDelta<'a> {
    #[serde(borrow, default)]
    pub d: Option<&'a RawValue>,
    #[serde(borrow, default)]
    pub reset: Option<&'a RawValue>,
    #[serde(borrow, default, deserialize_with = "present")]
    pub total: Option<&'a RawValue>,
    #[serde(borrow, default)]
    pub rm: Option<Vec<Text<'a>>>,
    #[serde(borrow, default)]
    pub put: Option<Vec<WireRow<'a>>>,
    #[serde(borrow, default)]
    pub chg: Option<Vec<WireChange<'a>>>,
    #[serde(borrow, default)]
    pub mv: Option<Vec<WireMove<'a>>>,
    #[serde(borrow, default, deserialize_with = "array")]
    pub agg: Option<&'a str>,
}

impl<'a> WireDelta<'a> {
    pub fn is_reset(&self) -> bool {
        self.reset.is_some_and(|raw| raw.get() == "true")
    }

    pub fn digest(&self) -> Option<Cow<'a, str>> {
        let raw = self.d?;
        if !raw.get().starts_with('"') {
            return None;
        }
        serde_json::from_str::<Text<'a>>(raw.get()).ok().map(|text| text.0).filter(|d| !d.is_empty())
    }

    pub fn total(&self) -> Option<Option<i64>> {
        let raw = self.total?;
        Some(serde_json::from_str::<Value>(raw.get()).ok().as_ref().and_then(total_of))
    }
}

pub(crate) type Deltas<'a> = Vec<(Text<'a>, Option<WireDelta<'a>>)>;

pub(crate) struct WireFrame<'a> {
    pub w: LiveWatermark,
    pub c: HashMap<String, LiveWatermark>,
    pub sid: Option<String>,
    pub q: Deltas<'a>,
}

#[derive(Deserialize)]
struct WireCut {
    s: Value,
    #[serde(default)]
    e: Option<Value>,
    #[serde(default)]
    vv: Option<Map<String, Value>>,
}

fn cut_of(w: &LiveWatermark, raw: &RawValue) -> Option<LiveWatermark> {
    if !raw.get().starts_with('{') {
        return None;
    }
    let cut: WireCut = serde_json::from_str(raw.get()).ok()?;
    let s = cut.s.as_i64()?;
    let e = match cut.e {
        None | Some(Value::Null) => w.e,
        Some(value) => value.as_i64()?,
    };
    let mut vv = w.vv.clone();
    for (node, value) in cut.vv.unwrap_or_default() {
        match value.as_u64() {
            Some(0) => {
                vv.remove(&node);
            }
            Some(_) => {
                vv.insert(node, value);
            }
            None => return None,
        }
    }
    vv.insert(w.n.clone(), Value::from(s));
    Some(LiveWatermark { e, n: w.n.clone(), s, vv })
}

fn cuts_of(w: &LiveWatermark, raw: Option<&RawValue>) -> HashMap<String, LiveWatermark> {
    let Some(raw) = raw.filter(|raw| raw.get().starts_with('{')) else {
        return HashMap::new();
    };
    let Ok(entries) = serde_json::from_str::<HashMap<String, &RawValue>>(raw.get()) else {
        return HashMap::new();
    };
    entries.into_iter().filter_map(|(alias, cut)| cut_of(w, cut).map(|cut| (alias, cut))).collect()
}

fn frame_of<'a>(w: LiveWatermark, c: Option<&RawValue>, sid: Option<&RawValue>, q: Deltas<'a>) -> WireFrame<'a> {
    let c = cuts_of(&w, c);
    let sid = Some(crate::realtime::raw_text(sid)).filter(|sid| !sid.is_empty());
    WireFrame { w, c, sid, q }
}

struct Lazy<'a>(Option<WireDelta<'a>>);

struct LazyVisitor<'a>(PhantomData<&'a ()>);

impl<'de: 'a, 'a> Visitor<'de> for LazyVisitor<'a> {
    type Value = Lazy<'a>;

    fn expecting(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str("a query delta")
    }

    fn visit_map<A: MapAccess<'de>>(self, map: A) -> Result<Self::Value, A::Error> {
        WireDelta::deserialize(serde::de::value::MapAccessDeserializer::new(map)).map(|delta| Lazy(Some(delta)))
    }

    fn visit_seq<A: SeqAccess<'de>>(self, mut seq: A) -> Result<Self::Value, A::Error> {
        while seq.next_element::<IgnoredAny>()?.is_some() {}
        Ok(Lazy(None))
    }

    fn visit_bool<E: Error>(self, _: bool) -> Result<Self::Value, E> {
        Ok(Lazy(None))
    }

    fn visit_i64<E: Error>(self, _: i64) -> Result<Self::Value, E> {
        Ok(Lazy(None))
    }

    fn visit_u64<E: Error>(self, _: u64) -> Result<Self::Value, E> {
        Ok(Lazy(None))
    }

    fn visit_f64<E: Error>(self, _: f64) -> Result<Self::Value, E> {
        Ok(Lazy(None))
    }

    fn visit_str<E: Error>(self, _: &str) -> Result<Self::Value, E> {
        Ok(Lazy(None))
    }

    fn visit_unit<E: Error>(self) -> Result<Self::Value, E> {
        Ok(Lazy(None))
    }
}

impl<'de: 'a, 'a> Deserialize<'de> for Lazy<'a> {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        deserializer.deserialize_any(LazyVisitor(PhantomData))
    }
}

struct Entries<'a, V>(Vec<(Text<'a>, V)>);

struct EntriesVisitor<'a, V>(PhantomData<(&'a (), V)>);

impl<'de: 'a, 'a, V: Deserialize<'de>> Visitor<'de> for EntriesVisitor<'a, V> {
    type Value = Entries<'a, V>;

    fn expecting(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str("a map of query deltas")
    }

    fn visit_map<A: MapAccess<'de>>(self, mut map: A) -> Result<Self::Value, A::Error> {
        let mut entries = Vec::with_capacity(map.size_hint().unwrap_or(1));
        while let Some(entry) = map.next_entry::<Text<'de>, V>()? {
            entries.push(entry);
        }
        Ok(Entries(entries))
    }
}

impl<'de: 'a, 'a, V: Deserialize<'de>> Deserialize<'de> for Entries<'a, V> {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        deserializer.deserialize_map(EntriesVisitor(PhantomData))
    }
}

#[derive(Deserialize)]
struct FastFrame<'a> {
    w: LiveWatermark,
    #[serde(borrow, default)]
    c: Option<&'a RawValue>,
    #[serde(borrow, default)]
    sid: Option<&'a RawValue>,
    #[serde(borrow, default)]
    q: Option<Entries<'a, Lazy<'a>>>,
}

#[derive(Deserialize)]
struct RawFrame<'a> {
    w: LiveWatermark,
    #[serde(borrow, default)]
    c: Option<&'a RawValue>,
    #[serde(borrow, default)]
    sid: Option<&'a RawValue>,
    #[serde(borrow, default)]
    q: Option<Entries<'a, &'a RawValue>>,
}

pub(crate) fn parse_frame(data: &str) -> Option<WireFrame<'_>> {
    if let Ok(frame) = serde_json::from_str::<FastFrame<'_>>(data) {
        let q = frame.q.map(|entries| entries.0.into_iter().map(|(name, delta)| (name, delta.0)).collect()).unwrap_or_default();
        return Some(frame_of(frame.w, frame.c, frame.sid, q));
    }
    let frame = serde_json::from_str::<RawFrame<'_>>(data).ok()?;
    let q = frame.q.map(|entries| entries.0.into_iter().map(|(name, raw)| (name, parse_delta(raw))).collect()).unwrap_or_default();
    Some(frame_of(frame.w, frame.c, frame.sid, q))
}

pub(crate) fn parse_delta(raw: &RawValue) -> Option<WireDelta<'_>> {
    if !raw.get().starts_with('{') {
        return None;
    }
    serde_json::from_str(raw.get()).ok()
}

#[non_exhaustive]
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct LiveWireError {
    pub q: Option<String>,
    pub code: String,
    pub message: String,
    pub retryable: bool,
}

#[derive(Deserialize, Default)]
struct RawWireError<'a> {
    #[serde(borrow, default)]
    q: Option<&'a RawValue>,
    #[serde(borrow, default)]
    code: Option<&'a RawValue>,
    #[serde(borrow, default)]
    message: Option<&'a RawValue>,
    #[serde(default)]
    retryable: Option<Value>,
}

pub(crate) fn parse_wire_error(data: &str) -> LiveWireError {
    use crate::realtime::raw_text;
    let raw: RawWireError<'_> = serde_json::from_str(data).unwrap_or_default();
    let q = Some(raw_text(raw.q)).filter(|q| !q.is_empty());
    let code = Some(raw_text(raw.code)).filter(|c| !c.is_empty()).unwrap_or_else(|| String::from("live_error"));
    let message = Some(raw_text(raw.message))
        .filter(|m| !m.is_empty())
        .unwrap_or_else(|| String::from("The live query failed."));
    LiveWireError { q, code, message, retryable: raw.retryable == Some(Value::Bool(true)) }
}

#[cfg(test)]
pub(crate) fn parse_field_op(op: &Value) -> Option<FieldOp<'_>> {
    let items = op.as_array()?;
    let kind = items.first()?.as_str()?;
    let path: Vec<Cow<'_, str>> = items
        .get(1)?
        .as_array()?
        .iter()
        .map(|segment| segment.as_str().map(Cow::Borrowed))
        .collect::<Option<Vec<Cow<'_, str>>>>()?;
    match FieldOp::of(kind, path, items.get(2).cloned()) {
        FieldOp::Invalid => None,
        op => Some(op),
    }
}

fn apply_in(map: &mut Map<String, Value>, path: &[Cow<'_, str>], value: Option<Value>) -> bool {
    let Some((last, parents)) = path.split_last() else {
        return false;
    };
    let mut current = map;
    for segment in parents {
        let key = segment.as_ref();
        if !current.contains_key(key) {
            if value.is_none() {
                return true;
            }
            current.insert(key.to_owned(), Value::Object(Map::new()));
        }
        match current.get_mut(key) {
            Some(Value::Object(child)) => current = child,
            _ => return false,
        }
    }
    let key = last.as_ref();
    match value {
        Some(value) => match current.get_mut(key) {
            Some(slot) => {
                if *slot != value {
                    *slot = value;
                }
            }
            None => {
                current.insert(key.to_owned(), value);
            }
        },
        None => {
            current.remove(key);
        }
    }
    true
}

pub(crate) struct RowFields<'a> {
    pub created_at: &'a mut String,
    pub updated_at: &'a mut String,
    pub data: &'a mut Value,
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum Root {
    CreatedAt,
    UpdatedAt,
    Data,
}

fn root_of(op: &FieldOp<'_>) -> Option<(Root, bool)> {
    let (root, rest) = op.path().split_first()?;
    let root = match root.as_ref() {
        "createdAt" => Root::CreatedAt,
        "updatedAt" => Root::UpdatedAt,
        "data" => Root::Data,
        _ => return None,
    };
    Some((root, rest.is_empty()))
}

fn apply_op(row: &mut RowFields<'_>, op: FieldOp<'_>) -> bool {
    let Some((root, leaf)) = root_of(&op) else {
        return false;
    };
    match (root, op, leaf) {
        (Root::CreatedAt, FieldOp::Set(_, Value::String(text)), true) => {
            *row.created_at = text;
            true
        }
        (Root::UpdatedAt, FieldOp::Set(_, Value::String(text)), true) => {
            *row.updated_at = text;
            true
        }
        (Root::Data, FieldOp::Set(_, value @ Value::Object(_)), true) => {
            *row.data = value;
            true
        }
        (Root::Data, FieldOp::Set(path, value), false) => apply_data(row.data, &path, Some(value)),
        (Root::Data, FieldOp::Unset(path), false) => apply_data(row.data, &path, None),
        _ => false,
    }
}

fn apply_data(data: &mut Value, path: &[Cow<'_, str>], value: Option<Value>) -> bool {
    match (data.as_object_mut(), path.get(1..)) {
        (Some(map), Some(rest)) => apply_in(map, rest, value),
        _ => false,
    }
}

pub(crate) fn apply_field_ops(mut row: RowFields<'_>, ops: Vec<FieldOp<'_>>) -> bool {
    ops.into_iter().all(|op| apply_op(&mut row, op))
}

#[cfg(test)]
pub(crate) fn digest_input(total: Option<i64>, order: &[String], hashes: &HashMap<String, String>) -> Vec<u8> {
    let rows = order.iter().map(|id| (id.as_str(), hashes.get(id).map_or("", String::as_str)));
    digest_rows(total, order.len(), rows)
}

pub(crate) fn digest_rows<'r>(total: Option<i64>, count: usize, rows: impl Iterator<Item = (&'r str, &'r str)> + Clone) -> Vec<u8> {
    let capacity = 18 + rows.clone().map(|(id, hash)| id.len() + hash.len() + 18).sum::<usize>();
    let mut out = Vec::with_capacity(capacity);
    out.push(0x71);
    match total {
        None => out.push(0),
        Some(value) => {
            out.push(1);
            out.extend_from_slice(&value.to_le_bytes());
        }
    }
    let count = i64::try_from(count).unwrap_or(i64::MAX);
    out.extend_from_slice(&count.to_le_bytes());
    let text = |value: &str, out: &mut Vec<u8>| {
        out.push(1);
        let len = i64::try_from(value.len()).unwrap_or(i64::MAX);
        out.extend_from_slice(&len.to_le_bytes());
        out.extend_from_slice(value.as_bytes());
    };
    for (id, hash) in rows {
        text(id, &mut out);
        text(hash, &mut out);
    }
    out
}

pub fn base64_url(bytes: &[u8]) -> String {
    const ALPHABET: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
    let mut out = String::with_capacity(bytes.len().div_ceil(3) * 4);
    for chunk in bytes.chunks(3) {
        let b0 = chunk.first().copied().map_or(0, u32::from);
        let b1 = chunk.get(1).copied().map_or(0, u32::from);
        let b2 = chunk.get(2).copied().map_or(0, u32::from);
        let triple = (b0 << 16) | (b1 << 8) | b2;
        let symbols = chunk.len() + 1;
        for index in 0..symbols {
            let shift = 18 - 6 * index;
            let sextet = ((triple >> shift) & 0x3f) as usize;
            out.push(char::from(ALPHABET.get(sextet).copied().unwrap_or(b'A')));
        }
    }
    out
}

#[cfg(test)]
pub(crate) fn live_digest(total: Option<i64>, order: &[String], hashes: &HashMap<String, String>) -> String {
    digest_text(&digest_input(total, order, hashes))
}

pub(crate) fn digest_text(input: &[u8]) -> String {
    let hash = Sha256::digest(input);
    base64_url(hash.get(..8).unwrap_or_default())
}

pub(crate) fn total_of(value: &Value) -> Option<i64> {
    value.as_i64().or_else(|| value.as_f64().filter(|f| f.is_finite()).map(|f| f.trunc() as i64))
}
