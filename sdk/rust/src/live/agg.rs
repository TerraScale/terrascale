use serde::de::{DeserializeSeed, Deserializer, Error, MapAccess, SeqAccess, Visitor};
use serde_json::{Map, Number, Value};
use std::fmt;

use crate::text::Text;

struct InPlace<'v>(&'v mut Value);

impl<'de> DeserializeSeed<'de> for InPlace<'_> {
    type Value = ();

    fn deserialize<D: Deserializer<'de>>(self, deserializer: D) -> Result<(), D::Error> {
        deserializer.deserialize_any(self)
    }
}

fn set_text(target: &mut Value, text: &str) {
    match target {
        Value::String(current) => {
            current.clear();
            current.push_str(text);
        }
        other => *other = Value::String(text.to_owned()),
    }
}

impl<'de> Visitor<'de> for InPlace<'_> {
    type Value = ();

    fn expecting(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str("any JSON value")
    }

    fn visit_bool<E: Error>(self, value: bool) -> Result<(), E> {
        *self.0 = Value::Bool(value);
        Ok(())
    }

    fn visit_i64<E: Error>(self, value: i64) -> Result<(), E> {
        *self.0 = Value::Number(value.into());
        Ok(())
    }

    fn visit_u64<E: Error>(self, value: u64) -> Result<(), E> {
        *self.0 = Value::Number(value.into());
        Ok(())
    }

    fn visit_f64<E: Error>(self, value: f64) -> Result<(), E> {
        *self.0 = Number::from_f64(value).map_or(Value::Null, Value::Number);
        Ok(())
    }

    fn visit_str<E: Error>(self, value: &str) -> Result<(), E> {
        set_text(self.0, value);
        Ok(())
    }

    fn visit_string<E: Error>(self, value: String) -> Result<(), E> {
        *self.0 = Value::String(value);
        Ok(())
    }

    fn visit_unit<E: Error>(self) -> Result<(), E> {
        *self.0 = Value::Null;
        Ok(())
    }

    fn visit_none<E: Error>(self) -> Result<(), E> {
        *self.0 = Value::Null;
        Ok(())
    }

    fn visit_some<D: Deserializer<'de>>(self, deserializer: D) -> Result<(), D::Error> {
        deserializer.deserialize_any(self)
    }

    fn visit_seq<A: SeqAccess<'de>>(self, mut seq: A) -> Result<(), A::Error> {
        if !self.0.is_array() {
            *self.0 = Value::Array(Vec::new());
        }
        let Value::Array(items) = self.0 else {
            return Err(A::Error::custom("array expected"));
        };
        let mut index = 0;
        loop {
            if index == items.len() {
                items.push(Value::Null);
            }
            let Some(slot) = items.get_mut(index) else {
                return Err(A::Error::custom("array slot missing"));
            };
            if seq.next_element_seed(InPlace(slot))?.is_none() {
                break;
            }
            index += 1;
        }
        items.truncate(index);
        Ok(())
    }

    fn visit_map<A: MapAccess<'de>>(self, mut map: A) -> Result<(), A::Error> {
        let mut previous = match std::mem::take(self.0) {
            Value::Object(entries) => entries,
            _ => Map::new(),
        };
        let mut next = Map::new();
        while let Some(key) = map.next_key::<Text<'de>>()? {
            let (name, mut slot) = previous.remove_entry(key.as_str()).unwrap_or_else(|| (key.0.into_owned(), Value::Null));
            map.next_value_seed(InPlace(&mut slot))?;
            next.insert(name, slot);
        }
        *self.0 = Value::Object(next);
        Ok(())
    }
}

struct Rows<'v>(&'v mut Vec<Value>);

impl<'de> Visitor<'de> for Rows<'_> {
    type Value = ();

    fn expecting(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str("an array of aggregate rows")
    }

    fn visit_seq<A: SeqAccess<'de>>(self, mut seq: A) -> Result<(), A::Error> {
        let rows = self.0;
        let mut index = 0;
        loop {
            if index == rows.len() {
                rows.push(Value::Null);
            }
            let Some(slot) = rows.get_mut(index) else {
                return Err(A::Error::custom("row slot missing"));
            };
            if seq.next_element_seed(InPlace(slot))?.is_none() {
                break;
            }
            if slot.is_object() {
                index += 1;
            }
        }
        rows.truncate(index);
        Ok(())
    }
}

pub(crate) fn reuse_rows(text: &str, rows: &mut Vec<Value>) -> bool {
    let mut deserializer = serde_json::Deserializer::from_str(text);
    deserializer.deserialize_seq(Rows(rows)).is_ok() && deserializer.end().is_ok()
}

pub(crate) fn fresh_rows(text: &str) -> Vec<Value> {
    let rows: Vec<Value> = serde_json::from_str(text).unwrap_or_default();
    rows.into_iter().filter(Value::is_object).collect()
}
