use serde::de::{Error, IgnoredAny, MapAccess, SeqAccess, Visitor};
use serde::{Deserialize, Deserializer, Serialize};
use serde_json::value::RawValue;
use serde_json::{Map, Value};
use sha2::{Digest, Sha256};
use std::borrow::Cow;
use std::collections::HashMap;
use std::fmt;
use std::marker::PhantomData;

use crate::sse::{find_any2, scan_delimited_end};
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

pub(crate) enum OneOrMany<T> {
    One(T),
    Many(Vec<T>),
}

impl<T> OneOrMany<T> {
    #[cfg(test)]
    pub fn into_vec(self) -> Vec<T> {
        match self {
            Self::One(item) => vec![item],
            Self::Many(items) => items,
        }
    }
}

impl<'de, T: Deserialize<'de>> Deserialize<'de> for OneOrMany<T> {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        struct SeqV<T>(PhantomData<T>);
        impl<'de, T: Deserialize<'de>> Visitor<'de> for SeqV<T> {
            type Value = OneOrMany<T>;
            fn expecting(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result { f.write_str("a sequence") }
            fn visit_seq<A: SeqAccess<'de>>(self, mut seq: A) -> Result<Self::Value, A::Error> {
                let Some(first) = seq.next_element::<T>()? else { return Ok(OneOrMany::Many(Vec::new())); };
                let Some(second) = seq.next_element::<T>()? else { return Ok(OneOrMany::One(first)); };
                let mut items = Vec::with_capacity(seq.size_hint().unwrap_or(2).saturating_add(2));
                items.extend([first, second]);
                while let Some(item) = seq.next_element::<T>()? { items.push(item); }
                Ok(OneOrMany::Many(items))
            }
        }
        deserializer.deserialize_seq(SeqV(PhantomData))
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

const MAX_FIELD_OP_DEPTH: usize = 64;

#[cfg(test)]
#[derive(Debug, Clone, PartialEq)]
pub(crate) enum FieldOp<'a> {
    Set(Vec<Cow<'a, str>>, Value),
    Unset(Vec<Cow<'a, str>>),
    Invalid,
}

#[cfg(test)]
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
}

pub(crate) enum OpPath<'a> {
    One(Cow<'a, str>),
    Two(Cow<'a, str>, Cow<'a, str>),
    Three(Cow<'a, str>, Cow<'a, str>, Cow<'a, str>),
    Many(Vec<Cow<'a, str>>),
    Invalid,
}

impl<'a> OpPath<'a> {
    fn root(&self) -> Option<&str> {
        match self {
            Self::One(a) | Self::Two(a, _) | Self::Three(a, _, _) => Some(a.as_ref()),
            Self::Many(v) => v.first().map(Cow::as_ref),
            Self::Invalid => None,
        }
    }

    fn is_leaf(&self) -> bool {
        matches!(self, Self::One(_))
    }
}

struct PathVisitor<'a>(PhantomData<&'a ()>);

impl<'de: 'a, 'a> Visitor<'de> for PathVisitor<'a> {
    type Value = OpPath<'a>;
    fn expecting(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result { f.write_str("a field path array") }
    fn visit_seq<A: SeqAccess<'de>>(self, mut seq: A) -> Result<Self::Value, A::Error> {
        let Some(s0) = seq.next_element::<Text<'de>>()? else { return Ok(OpPath::Invalid); };
        let Some(s1) = seq.next_element::<Text<'de>>()? else { return Ok(OpPath::One(s0.0)); };
        let Some(s2) = seq.next_element::<Text<'de>>()? else { return Ok(OpPath::Two(s0.0, s1.0)); };
        let Some(s3) = seq.next_element::<Text<'de>>()? else { return Ok(OpPath::Three(s0.0, s1.0, s2.0)); };
        let mut items = vec![s0.0, s1.0, s2.0, s3.0];
        while let Some(seg) = seq.next_element::<Text<'de>>()? {
            if items.len() >= MAX_FIELD_OP_DEPTH {
                while seq.next_element::<IgnoredAny>()?.is_some() {}
                return Ok(OpPath::Invalid);
            }
            items.push(seg.0);
        }
        Ok(OpPath::Many(items))
    }
}

struct PathDe<'a>(OpPath<'a>);

impl<'de: 'a, 'a> Deserialize<'de> for PathDe<'a> {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        deserializer.deserialize_seq(PathVisitor(PhantomData)).map(PathDe)
    }
}

pub(crate) enum OpValue<'a> {
    Str(Cow<'a, str>),
    Other(Value),
}

struct OpValueVisitor<'a>(PhantomData<&'a ()>);

impl<'de: 'a, 'a> Visitor<'de> for OpValueVisitor<'a> {
    type Value = OpValue<'a>;
    fn expecting(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str("a JSON value")
    }
    fn visit_borrowed_str<E: Error>(self, v: &'de str) -> Result<Self::Value, E> { Ok(OpValue::Str(Cow::Borrowed(v))) }
    fn visit_str<E: Error>(self, v: &str) -> Result<Self::Value, E> { Ok(OpValue::Str(Cow::Owned(v.to_owned()))) }
    fn visit_string<E: Error>(self, v: String) -> Result<Self::Value, E> { Ok(OpValue::Str(Cow::Owned(v))) }
    fn visit_bool<E: Error>(self, v: bool) -> Result<Self::Value, E> { Ok(OpValue::Other(Value::Bool(v))) }
    fn visit_i64<E: Error>(self, v: i64) -> Result<Self::Value, E> { Ok(OpValue::Other(Value::Number(v.into()))) }
    fn visit_u64<E: Error>(self, v: u64) -> Result<Self::Value, E> { Ok(OpValue::Other(Value::Number(v.into()))) }
    fn visit_f64<E: Error>(self, v: f64) -> Result<Self::Value, E> {
        Ok(OpValue::Other(serde_json::Number::from_f64(v).map_or(Value::Null, Value::Number)))
    }
    fn visit_unit<E: Error>(self) -> Result<Self::Value, E> { Ok(OpValue::Other(Value::Null)) }
    fn visit_seq<A: SeqAccess<'de>>(self, seq: A) -> Result<Self::Value, A::Error> {
        Value::deserialize(serde::de::value::SeqAccessDeserializer::new(seq)).map(OpValue::Other)
    }
    fn visit_map<A: MapAccess<'de>>(self, map: A) -> Result<Self::Value, A::Error> {
        Value::deserialize(serde::de::value::MapAccessDeserializer::new(map)).map(OpValue::Other)
    }
}

impl<'de: 'a, 'a> Deserialize<'de> for OpValue<'a> {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        deserializer.deserialize_any(OpValueVisitor(PhantomData))
    }
}

pub(crate) enum WireOp<'a> {
    Set(OpPath<'a>, OpValue<'a>),
    Unset(OpPath<'a>),
    Invalid,
}

struct WireOpVisitor<'a>(PhantomData<&'a ()>);

impl<'de: 'a, 'a> Visitor<'de> for WireOpVisitor<'a> {
    type Value = WireOp<'a>;
    fn expecting(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result { f.write_str("a field operation array") }
    fn visit_seq<A: SeqAccess<'de>>(self, mut seq: A) -> Result<Self::Value, A::Error> {
        let Some(kind) = seq.next_element::<Text<'de>>()? else { return Ok(WireOp::Invalid); };
        let Some(PathDe(path)) = seq.next_element::<PathDe<'de>>()? else { return Ok(WireOp::Invalid); };
        if matches!(path, OpPath::Invalid) {
            while seq.next_element::<IgnoredAny>()?.is_some() {}
            return Ok(WireOp::Invalid);
        }
        let op = match kind.as_str() {
            "=" => seq.next_element::<OpValue<'de>>()?.map_or(WireOp::Invalid, |v| WireOp::Set(path, v)),
            "-" => WireOp::Unset(path),
            _ => WireOp::Invalid,
        };
        while seq.next_element::<IgnoredAny>()?.is_some() {}
        Ok(op)
    }
}

impl<'de: 'a, 'a> Deserialize<'de> for WireOp<'a> {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        deserializer.deserialize_seq(WireOpVisitor(PhantomData))
    }
}

pub(crate) enum SmallOps<'a> {
    Empty,
    One(WireOp<'a>),
    Two(WireOp<'a>, WireOp<'a>),
    Three(WireOp<'a>, WireOp<'a>, WireOp<'a>),
    Many(Vec<WireOp<'a>>),
}

impl<'de: 'a, 'a> Deserialize<'de> for SmallOps<'a> {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        struct V<'a>(PhantomData<&'a ()>);
        impl<'de: 'a, 'a> Visitor<'de> for V<'a> {
            type Value = SmallOps<'a>;
            fn expecting(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result { f.write_str("a sequence of field operations") }
            fn visit_seq<A: SeqAccess<'de>>(self, mut seq: A) -> Result<Self::Value, A::Error> {
                let Some(o0) = seq.next_element::<WireOp<'de>>()? else { return Ok(SmallOps::Empty); };
                let Some(o1) = seq.next_element::<WireOp<'de>>()? else { return Ok(SmallOps::One(o0)); };
                let Some(o2) = seq.next_element::<WireOp<'de>>()? else { return Ok(SmallOps::Two(o0, o1)); };
                let Some(o3) = seq.next_element::<WireOp<'de>>()? else { return Ok(SmallOps::Three(o0, o1, o2)); };
                let mut items = vec![o0, o1, o2, o3];
                while let Some(op) = seq.next_element::<WireOp<'de>>()? { items.push(op); }
                Ok(SmallOps::Many(items))
            }
        }
        deserializer.deserialize_seq(V(PhantomData))
    }
}

#[derive(Deserialize)]
pub(crate) struct WireChange<'a>(
    #[serde(borrow)] pub Text<'a>,
    #[serde(borrow)] pub Text<'a>,
    #[serde(borrow)] pub SmallOps<'a>,
);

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

#[derive(Default, Deserialize)]
pub(crate) struct WireDelta<'a> {
    #[serde(borrow, default)]
    pub d: Option<&'a RawValue>,
    #[serde(borrow, default)]
    pub reset: Option<&'a RawValue>,
    #[serde(borrow, default, deserialize_with = "present")]
    pub total: Option<&'a RawValue>,
    #[serde(borrow, default)]
    pub rm: Option<OneOrMany<Text<'a>>>,
    #[serde(borrow, default)]
    pub put: Option<OneOrMany<WireRow<'a>>>,
    #[serde(borrow, default)]
    pub chg: Option<OneOrMany<WireChange<'a>>>,
    #[serde(borrow, default)]
    pub mv: Option<OneOrMany<WireMove<'a>>>,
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
        Some(parse_total_raw(raw.get()))
    }
}

fn parse_total_raw(text: &str) -> Option<i64> {
    if text == "null" {
        return None;
    }
    if let Ok(value) = text.parse::<i64>() {
        return Some(value);
    }
    serde_json::from_str::<Value>(text).ok().as_ref().and_then(total_of)
}

pub(crate) type Deltas<'a> = OneOrMany<(Text<'a>, Option<WireDelta<'a>>)>;

pub(crate) struct RawWireFrame<'a> {
    pub w_raw: &'a str,
    pub c: Option<&'a RawValue>,
    pub sid: Option<String>,
    pub q: Option<Deltas<'a>>,
}

#[cfg(test)]
pub(crate) struct WireFrame<'a> {
    pub w: LiveWatermark,
    pub c: HashMap<String, LiveWatermark>,
    pub sid: Option<String>,
    #[allow(dead_code)]
    pub q: Vec<(Text<'a>, Option<WireDelta<'a>>)>,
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
    if !raw.get().starts_with('{') { return None; }
    let cut: WireCut = serde_json::from_str(raw.get()).ok()?;
    let s = cut.s.as_i64()?;
    let e = match cut.e { None | Some(Value::Null) => w.e, Some(value) => value.as_i64()? };
    let mut vv = w.vv.clone();
    for (node, value) in cut.vv.unwrap_or_default() {
        match value.as_u64() {
            Some(0) => { vv.remove(&node); }
            Some(_) => { vv.insert(node, value); }
            None => return None,
        }
    }
    vv.insert(w.n.clone(), Value::from(s));
    Some(LiveWatermark { e, n: w.n.clone(), s, vv })
}

pub(crate) fn cuts_of(w: &LiveWatermark, raw: Option<&RawValue>) -> HashMap<String, LiveWatermark> {
    let Some(raw) = raw.filter(|raw| raw.get().starts_with('{')) else {
        return HashMap::new();
    };
    let Ok(entries) = serde_json::from_str::<HashMap<String, &RawValue>>(raw.get()) else {
        return HashMap::new();
    };
    entries.into_iter().filter_map(|(alias, cut)| cut_of(w, cut).map(|cut| (alias, cut))).collect()
}

pub(crate) fn parse_watermark(raw: &str) -> Option<LiveWatermark> {
    serde_json::from_str(raw).ok()
}

struct Lazy<'a>(Option<WireDelta<'a>>);

struct LazyVisitor<'a>(PhantomData<&'a ()>);

impl<'de: 'a, 'a> Visitor<'de> for LazyVisitor<'a> {
    type Value = Lazy<'a>;
    fn expecting(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result { f.write_str("a query delta") }
    fn visit_map<A: MapAccess<'de>>(self, map: A) -> Result<Self::Value, A::Error> {
        WireDelta::deserialize(serde::de::value::MapAccessDeserializer::new(map)).map(|delta| Lazy(Some(delta)))
    }
    fn visit_seq<A: SeqAccess<'de>>(self, mut seq: A) -> Result<Self::Value, A::Error> {
        while seq.next_element::<IgnoredAny>()?.is_some() {}
        Ok(Lazy(None))
    }
    fn visit_bool<E: Error>(self, _: bool) -> Result<Self::Value, E> { Ok(Lazy(None)) }
    fn visit_i64<E: Error>(self, _: i64) -> Result<Self::Value, E> { Ok(Lazy(None)) }
    fn visit_u64<E: Error>(self, _: u64) -> Result<Self::Value, E> { Ok(Lazy(None)) }
    fn visit_f64<E: Error>(self, _: f64) -> Result<Self::Value, E> { Ok(Lazy(None)) }
    fn visit_str<E: Error>(self, _: &str) -> Result<Self::Value, E> { Ok(Lazy(None)) }
    fn visit_unit<E: Error>(self) -> Result<Self::Value, E> { Ok(Lazy(None)) }
}

impl<'de: 'a, 'a> Deserialize<'de> for Lazy<'a> {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        deserializer.deserialize_any(LazyVisitor(PhantomData))
    }
}

struct Entries<'a, V>(OneOrMany<(Text<'a>, V)>);

struct EntriesVisitor<'a, V>(PhantomData<(&'a (), V)>);

impl<'de: 'a, 'a, V: Deserialize<'de>> Visitor<'de> for EntriesVisitor<'a, V> {
    type Value = Entries<'a, V>;
    fn expecting(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result { f.write_str("a map of query deltas") }
    fn visit_map<A: MapAccess<'de>>(self, mut map: A) -> Result<Self::Value, A::Error> {
        let Some(first) = map.next_entry::<Text<'de>, V>()? else { return Ok(Entries(OneOrMany::Many(Vec::new()))); };
        let Some(second) = map.next_entry::<Text<'de>, V>()? else { return Ok(Entries(OneOrMany::One(first))); };
        let mut entries = Vec::with_capacity(map.size_hint().unwrap_or(2).saturating_add(2));
        entries.extend([first, second]);
        while let Some(entry) = map.next_entry::<Text<'de>, V>()? { entries.push(entry); }
        Ok(Entries(OneOrMany::Many(entries)))
    }
}

impl<'de: 'a, 'a, V: Deserialize<'de>> Deserialize<'de> for Entries<'a, V> {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        deserializer.deserialize_map(EntriesVisitor(PhantomData))
    }
}

#[derive(Deserialize)]
struct FastFrame<'a> {
    #[serde(borrow)]
    w: &'a RawValue,
    #[serde(borrow, default)]
    c: Option<&'a RawValue>,
    #[serde(borrow, default)]
    sid: Option<&'a RawValue>,
    #[serde(borrow, default)]
    q: Option<Entries<'a, Lazy<'a>>>,
}
#[derive(Deserialize)]
struct RawFrame<'a> {
    #[serde(borrow)]
    w: &'a RawValue,
    #[serde(borrow, default)]
    c: Option<&'a RawValue>,
    #[serde(borrow, default)]
    sid: Option<&'a RawValue>,
    #[serde(borrow, default)]
    q: Option<Entries<'a, &'a RawValue>>,
}

pub(crate) struct FastAggFrame<'a> {
    pub w_raw: &'a str,
    pub query: &'a str,
    pub reset: bool,
    pub agg_raw: &'a str,
}

pub(crate) fn parse_agg_fast(data: &str) -> Option<FastAggFrame<'_>> {
    let bytes = data.as_bytes();
    bytes.strip_prefix(br#"{"w":"#)?;
    let w_start = 5;
    let w_end = scan_delimited_end(bytes, w_start, b'{', b'}')?;
    let after_w = bytes.get(w_end..)?.strip_prefix(br#","q":{""#)?;
    let name_start = w_end + 7;
    let name_end = name_start + find_any2(after_w, b'"', b'\\')?;
    if bytes.get(name_end) != Some(&b'"') {
        return None;
    }
    bytes.get(name_end + 1..)?.strip_prefix(br#":{"#)?;
    let mut cursor = name_end + 3;
    let mut reset = false;
    if let Some(after_reset) = bytes.get(cursor..)?.strip_prefix(br#""reset":true,"#) {
        reset = true;
        cursor = bytes.len() - after_reset.len();
    }
    let after_agg_key = bytes.get(cursor..)?.strip_prefix(br#""agg":["#)?;
    let agg_start = bytes.len() - after_agg_key.len() - 1;
    let agg_end = scan_delimited_end(bytes, agg_start, b'[', b']')?;
    if bytes.get(agg_end..) != Some(b"}}}") {
        return None;
    }
    Some(FastAggFrame {
        w_raw: data.get(w_start..w_end)?,
        query: data.get(name_start..name_end)?,
        reset,
        agg_raw: data.get(agg_start..agg_end)?,
    })
}

pub(crate) fn parse_raw_frame(data: &str) -> Option<RawWireFrame<'_>> {
    if let Ok(frame) = serde_json::from_str::<FastFrame<'_>>(data) {
        let q = frame.q.map(|entries| match entries.0 {
            OneOrMany::One((name, delta)) => OneOrMany::One((name, delta.0)),
            OneOrMany::Many(items) => OneOrMany::Many(items.into_iter().map(|(name, delta)| (name, delta.0)).collect()),
        });
        let sid = Some(crate::realtime::raw_text(frame.sid)).filter(|sid| !sid.is_empty());
        return Some(RawWireFrame { w_raw: frame.w.get(), c: frame.c, sid, q });
    }
    let frame = serde_json::from_str::<RawFrame<'_>>(data).ok()?;
    let q = frame.q.map(|entries| match entries.0 {
        OneOrMany::One((name, raw)) => OneOrMany::One((name, parse_delta(raw))),
        OneOrMany::Many(items) => OneOrMany::Many(items.into_iter().map(|(name, raw)| (name, parse_delta(raw))).collect()),
    });
    let sid = Some(crate::realtime::raw_text(frame.sid)).filter(|sid| !sid.is_empty());
    Some(RawWireFrame { w_raw: frame.w.get(), c: frame.c, sid, q })
}

#[cfg(test)]
pub(crate) fn parse_frame(data: &str) -> Option<WireFrame<'_>> {
    let raw = parse_raw_frame(data)?;
    let w = parse_watermark(raw.w_raw)?;
    let c = cuts_of(&w, raw.c);
    let q = raw.q.map(OneOrMany::into_vec).unwrap_or_default();
    Some(WireFrame { w, c, sid: raw.sid, q })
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

fn assign_value(map: &mut Map<String, Value>, key: &str, value: Option<OpValue<'_>>) -> bool {
    match value {
        Some(OpValue::Str(text)) => match map.get_mut(key) {
            Some(Value::String(existing)) => {
                existing.clear();
                existing.push_str(text.as_ref());
            }
            Some(slot) => *slot = Value::String(text.into_owned()),
            None => { map.insert(key.to_owned(), Value::String(text.into_owned())); }
        },
        Some(OpValue::Other(val)) => match map.get_mut(key) {
            Some(slot) => if *slot != val { *slot = val; },
            None => { map.insert(key.to_owned(), val); }
        },
        None => { map.remove(key); }
    }
    true
}

enum Step<'m> {
    Child(&'m mut Map<String, Value>),
    Missing,
    NotObject,
}

fn step_map<'m>(map: &'m mut Map<String, Value>, key: &str, create: bool) -> Step<'m> {
    if !map.contains_key(key) {
        if !create { return Step::Missing; }
        map.insert(key.to_owned(), Value::Object(Map::new()));
    }
    match map.get_mut(key) {
        Some(Value::Object(child)) => Step::Child(child),
        _ => Step::NotObject,
    }
}

fn apply_data_path(data: &mut Value, path: &OpPath<'_>, value: Option<OpValue<'_>>) -> bool {
    let Some(mut current) = data.as_object_mut() else { return false; };
    let create = value.is_some();
    match path {
        OpPath::Two(_, key) => assign_value(current, key.as_ref(), value),
        OpPath::Three(_, parent, key) => match step_map(current, parent.as_ref(), create) {
            Step::Child(child) => assign_value(child, key.as_ref(), value),
            Step::Missing => true,
            Step::NotObject => false,
        },
        OpPath::Many(segments) => {
            let Some((last, parents)) = segments.get(1..).and_then(<[_]>::split_last) else { return false; };
            for seg in parents {
                match step_map(current, seg.as_ref(), create) {
                    Step::Child(child) => current = child,
                    Step::Missing => return true,
                    Step::NotObject => return false,
                }
            }
            assign_value(current, last.as_ref(), value)
        }
        OpPath::One(_) | OpPath::Invalid => false,
    }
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

fn apply_wire_op(row: &mut RowFields<'_>, op: WireOp<'_>) -> bool {
    let (path, value) = match op {
        WireOp::Set(path, value) => (path, Some(value)),
        WireOp::Unset(path) => (path, None),
        WireOp::Invalid => return false,
    };
    let root = match path.root() {
        Some("createdAt") => Root::CreatedAt,
        Some("updatedAt") => Root::UpdatedAt,
        Some("data") => Root::Data,
        _ => return false,
    };
    match (root, value, path.is_leaf()) {
        (Root::CreatedAt, Some(OpValue::Str(text)), true) => { row.created_at.clear(); row.created_at.push_str(text.as_ref()); true }
        (Root::UpdatedAt, Some(OpValue::Str(text)), true) => { row.updated_at.clear(); row.updated_at.push_str(text.as_ref()); true }
        (Root::Data, Some(OpValue::Other(value @ Value::Object(_))), true) => { *row.data = value; true }
        (Root::Data, value, false) => apply_data_path(row.data, &path, value),
        _ => false,
    }
}

pub(crate) fn apply_wire_ops(mut row: RowFields<'_>, ops: SmallOps<'_>) -> bool {
    match ops {
        SmallOps::Empty => true,
        SmallOps::One(o0) => apply_wire_op(&mut row, o0),
        SmallOps::Two(o0, o1) => apply_wire_op(&mut row, o0) && apply_wire_op(&mut row, o1),
        SmallOps::Three(o0, o1, o2) => {
            apply_wire_op(&mut row, o0) && apply_wire_op(&mut row, o1) && apply_wire_op(&mut row, o2)
        }
        SmallOps::Many(items) => items.into_iter().all(|op| apply_wire_op(&mut row, op)),
    }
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
