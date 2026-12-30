use serde::Serialize;
use serde_json::{Map, Value};
use std::collections::HashSet;

use crate::error::{SdkError, SdkResult};

pub const UNSET_KEY: &str = "$unset";

pub(crate) fn encode_object<B: Serialize + ?Sized>(body: &B, label: &str) -> SdkResult<Vec<u8>> {
    let bytes = serde_json::to_vec(body)
        .map_err(|e| SdkError::invalid_document(format!("{label} could not be serialized: {e}")))?;
    if bytes.first() == Some(&b'{') {
        Ok(bytes)
    } else {
        Err(SdkError::invalid_document(format!("{label} must be a JSON object.")))
    }
}

pub(crate) fn to_object<B: Serialize + ?Sized>(body: &B, label: &str) -> SdkResult<Map<String, Value>> {
    match serde_json::to_value(body) {
        Ok(Value::Object(map)) => Ok(map),
        Ok(_) => Err(SdkError::invalid_document(format!("{label} must be a JSON object."))),
        Err(e) => Err(SdkError::invalid_document(format!("{label} could not be serialized: {e}"))),
    }
}

pub(crate) fn contains_unset_key(bytes: &[u8]) -> bool {
    let mut rest = bytes;
    while let Some(at) = rest.iter().position(|&b| b == b'$') {
        let (before, after) = rest.split_at(at);
        if before.ends_with(b"\"") && after.starts_with(b"$unset\"") {
            return true;
        }
        rest = after.get(1..).unwrap_or_default();
    }
    false
}

fn collect<'a, I>(source: I, label: &str, seen: &mut HashSet<String>, out: &mut Vec<String>) -> SdkResult<()>
where
    I: IntoIterator<Item = Option<&'a str>>,
{
    for entry in source {
        match entry {
            Some(field) if !field.trim().is_empty() => {
                if seen.insert(field.to_owned()) {
                    out.push(field.to_owned());
                }
            }
            _ => {
                return Err(SdkError::validation_error(format!(
                    "{label} entries must be non-empty field name strings."
                )))
            }
        }
    }
    Ok(())
}

pub fn merge_unset_fields(existing: Option<&Value>, extra: &[String]) -> SdkResult<Vec<String>> {
    let mut seen = HashSet::new();
    let mut out = Vec::new();
    match existing {
        None => {}
        Some(Value::Array(items)) => collect(items.iter().map(Value::as_str), "\"$unset\"", &mut seen, &mut out)?,
        Some(_) => return Err(SdkError::validation_error("\"$unset\" must be an array of field names.")),
    }
    collect(extra.iter().map(|s| Some(s.as_str())), "The \"unset\" option", &mut seen, &mut out)?;
    Ok(out)
}

pub fn merge_unset_patch(mut patch: Map<String, Value>, unset: &[String]) -> SdkResult<Map<String, Value>> {
    let existing = patch.get(UNSET_KEY);
    let existing_len = match existing {
        Some(Value::Array(items)) => items.len(),
        _ => 0,
    };
    if existing.is_none() && unset.is_empty() {
        return Ok(patch);
    }
    let merged = merge_unset_fields(existing, unset)?;
    if unset.is_empty() && merged.len() == existing_len {
        return Ok(patch);
    }
    patch.insert(UNSET_KEY.to_owned(), Value::Array(merged.into_iter().map(Value::String).collect()));
    Ok(patch)
}

pub(crate) fn encode_patch<B: Serialize + ?Sized>(patch: &B, unset: &[String], label: &str) -> SdkResult<Vec<u8>> {
    if unset.is_empty() {
        let bytes = encode_object(patch, label)?;
        if !contains_unset_key(&bytes) {
            return Ok(bytes);
        }
    }
    let object = to_object(patch, label)?;
    let merged = merge_unset_patch(object, unset)?;
    serde_json::to_vec(&merged).map_err(|e| SdkError::invalid_document(format!("{label} could not be serialized: {e}")))
}
