use serde_json::Value;

use crate::enums::{FilterOp, SortDirection};
use crate::filter::FilterNode;
use crate::models::{QueryRequest, SortSpec};

type Encoded = Result<(), serde_json::Error>;

const fn op_name(op: FilterOp) -> &'static str {
    match op {
        FilterOp::Eq => "Eq",
        FilterOp::Neq => "Neq",
        FilterOp::Gt => "Gt",
        FilterOp::Gte => "Gte",
        FilterOp::Lt => "Lt",
        FilterOp::Lte => "Lte",
        FilterOp::In => "In",
        FilterOp::Contains => "Contains",
        FilterOp::StartsWith => "StartsWith",
        FilterOp::EndsWith => "EndsWith",
        FilterOp::IsNull => "IsNull",
        FilterOp::And => "And",
        FilterOp::Or => "Or",
        FilterOp::Not => "Not",
        FilterOp::Relation => "Relation",
        FilterOp::NotIn => "NotIn",
        FilterOp::IContains => "IContains",
        FilterOp::ArrayContains => "ArrayContains",
        FilterOp::Exists => "Exists",
    }
}

const fn direction_name(direction: SortDirection) -> &'static str {
    match direction {
        SortDirection::Asc => "Asc",
        SortDirection::Desc => "Desc",
    }
}

fn plain(text: &str) -> bool {
    text.bytes().all(|b| b >= 0x20 && b != b'"' && b != b'\\')
}

fn string(out: &mut Vec<u8>, text: &str) -> Encoded {
    if plain(text) {
        out.reserve(text.len() + 2);
        out.push(b'"');
        out.extend_from_slice(text.as_bytes());
        out.push(b'"');
        return Ok(());
    }
    serde_json::to_writer(&mut *out, text)
}

fn unsigned(out: &mut Vec<u8>, value: u64) {
    let mut buffer = [0u8; 20];
    let mut at = buffer.len();
    let mut rest = value;
    loop {
        at -= 1;
        if let Some(slot) = buffer.get_mut(at) {
            *slot = b'0' + (rest % 10) as u8;
        }
        rest /= 10;
        if rest == 0 || at == 0 {
            break;
        }
    }
    out.extend_from_slice(buffer.get(at..).unwrap_or_default());
}

fn value(out: &mut Vec<u8>, value: &Value) -> Encoded {
    match value {
        Value::Null => out.extend_from_slice(b"null"),
        Value::Bool(true) => out.extend_from_slice(b"true"),
        Value::Bool(false) => out.extend_from_slice(b"false"),
        Value::String(text) => return string(out, text),
        Value::Number(number) => match number.as_u64() {
            Some(n) => unsigned(out, n),
            None => return serde_json::to_writer(&mut *out, number),
        },
        Value::Array(_) | Value::Object(_) => return serde_json::to_writer(&mut *out, value),
    }
    Ok(())
}

fn key(out: &mut Vec<u8>, first: &mut bool, name: &[u8]) {
    if !std::mem::take(first) {
        out.push(b',');
    }
    out.push(b'"');
    out.extend_from_slice(name);
    out.extend_from_slice(b"\":");
}

pub(crate) fn filter(out: &mut Vec<u8>, node: &FilterNode) -> Encoded {
    out.extend_from_slice(b"{\"op\":\"");
    out.extend_from_slice(op_name(node.op).as_bytes());
    out.push(b'"');
    let mut first = false;
    if let Some(field) = &node.field {
        key(out, &mut first, b"field");
        string(out, field)?;
    }
    if let Some(item) = &node.value {
        key(out, &mut first, b"value");
        value(out, item)?;
    }
    if let Some(children) = &node.children {
        key(out, &mut first, b"children");
        out.push(b'[');
        for (index, child) in children.iter().enumerate() {
            if index > 0 {
                out.push(b',');
            }
            filter(out, child)?;
        }
        out.push(b']');
    }
    if let Some(name) = &node.relation_name {
        key(out, &mut first, b"relationName");
        string(out, name)?;
    }
    if let Some(inner) = &node.relation_filter {
        key(out, &mut first, b"relationFilter");
        filter(out, inner)?;
    }
    out.push(b'}');
    Ok(())
}

fn sort(out: &mut Vec<u8>, spec: &SortSpec) -> Encoded {
    out.extend_from_slice(b"{\"field\":");
    string(out, &spec.field)?;
    if let Some(direction) = spec.direction {
        out.extend_from_slice(b",\"direction\":\"");
        out.extend_from_slice(direction_name(direction).as_bytes());
        out.push(b'"');
    }
    out.push(b'}');
    Ok(())
}

pub(crate) fn query(out: &mut Vec<u8>, request: &QueryRequest) -> Encoded {
    out.push(b'{');
    let mut first = true;
    if let Some(node) = &request.filter {
        key(out, &mut first, b"where");
        filter(out, node)?;
    }
    if !request.sort.is_empty() {
        key(out, &mut first, b"sort");
        out.push(b'[');
        for (index, spec) in request.sort.iter().enumerate() {
            if index > 0 {
                out.push(b',');
            }
            sort(out, spec)?;
        }
        out.push(b']');
    }
    if !request.include.is_empty() {
        key(out, &mut first, b"include");
        serde_json::to_writer(&mut *out, &request.include)?;
    }
    if let Some(select) = &request.select {
        key(out, &mut first, b"select");
        out.push(b'[');
        for (index, field) in select.iter().enumerate() {
            if index > 0 {
                out.push(b',');
            }
            string(out, field)?;
        }
        out.push(b']');
    }
    if let Some(limit) = request.limit {
        key(out, &mut first, b"limit");
        unsigned(out, u64::from(limit));
    }
    if let Some(offset) = request.offset {
        key(out, &mut first, b"offset");
        unsigned(out, u64::from(offset));
    }
    if let Some(cursor) = &request.cursor {
        key(out, &mut first, b"cursor");
        string(out, cursor)?;
    }
    if let Some(total) = request.include_total {
        key(out, &mut first, b"includeTotal");
        out.extend_from_slice(if total { b"true" } else { b"false" });
    }
    out.push(b'}');
    Ok(())
}
