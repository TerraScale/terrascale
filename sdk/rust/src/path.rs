use crate::error::{SdkError, SdkResult};

const HEX: &[u8; 16] = b"0123456789ABCDEF";

fn is_unreserved(byte: u8) -> bool {
    byte.is_ascii_alphanumeric() || matches!(byte, b'-' | b'_' | b'.' | b'!' | b'~' | b'*' | b'\'' | b'(' | b')')
}

fn is_form_safe(byte: u8) -> bool {
    byte.is_ascii_alphanumeric() || matches!(byte, b'*' | b'.' | b'_' | b'-')
}

fn push_escaped(out: &mut String, byte: u8) {
    out.push('%');
    out.push(char::from(HEX[usize::from(byte >> 4)]));
    out.push(char::from(HEX[usize::from(byte & 0x0f)]));
}

pub fn encode_component_into(out: &mut String, value: &str) {
    for &byte in value.as_bytes() {
        if is_unreserved(byte) {
            out.push(char::from(byte));
        } else {
            push_escaped(out, byte);
        }
    }
}

#[cfg(test)]
pub(crate) fn encode_component(value: &str) -> String {
    let mut out = String::with_capacity(value.len());
    encode_component_into(&mut out, value);
    out
}

pub fn form_encode_into(out: &mut String, value: &str) {
    for &byte in value.as_bytes() {
        if is_form_safe(byte) {
            out.push(char::from(byte));
        } else if byte == b' ' {
            out.push('+');
        } else {
            push_escaped(out, byte);
        }
    }
}

pub fn form_body(fields: &[(&str, Option<&str>)]) -> String {
    let mut out = String::new();
    for (name, value) in fields {
        let Some(value) = value.filter(|v| !v.is_empty()) else {
            continue;
        };
        if !out.is_empty() {
            out.push('&');
        }
        form_encode_into(&mut out, name);
        out.push('=');
        form_encode_into(&mut out, value);
    }
    out
}

pub fn segment_problem(segment: &str) -> Option<&'static str> {
    if segment.is_empty() {
        return Some("empty path segments are not allowed.");
    }
    if segment == "." || segment == ".." {
        return Some("'.' and '..' path segments are not allowed.");
    }
    if segment.contains('\\') {
        return Some("backslashes are not allowed.");
    }
    if segment.chars().any(|c| c <= '\u{1f}' || c == '\u{7f}') {
        return Some("control characters are not allowed.");
    }
    None
}

pub fn validate_segment(segment: &str) -> SdkResult<()> {
    match segment_problem(segment) {
        None => Ok(()),
        Some(problem) => Err(SdkError::validation_error(format!(
            "Invalid path segment {segment:?}: {problem}"
        ))),
    }
}

pub fn path_of(segments: &[&str]) -> SdkResult<String> {
    let capacity = segments.iter().map(|s| s.len() + 1).sum();
    let mut out = String::with_capacity(capacity);
    for segment in segments {
        validate_segment(segment)?;
        out.push('/');
        encode_component_into(&mut out, segment);
    }
    Ok(out)
}

pub fn scoped_path(project_id: Option<&str>, rest: &[&str]) -> SdkResult<String> {
    match project_id.filter(|p| !p.is_empty()) {
        None => path_of(rest),
        Some(project) => {
            let mut segments = Vec::with_capacity(rest.len() + 2);
            segments.push("projects");
            segments.push(project);
            segments.extend_from_slice(rest);
            path_of(&segments)
        }
    }
}

pub fn key_path(key: &str) -> SdkResult<String> {
    let trimmed = key.trim_start_matches('/');
    if trimmed.is_empty() {
        return Err(SdkError::validation_error("Object key must not be empty."));
    }
    let mut out = String::with_capacity(trimmed.len());
    for (index, segment) in trimmed.split('/').enumerate() {
        if let Some(problem) = segment_problem(segment) {
            return Err(SdkError::validation_error(format!("Invalid object key {key:?}: {problem}")));
        }
        if index > 0 {
            out.push('/');
        }
        encode_component_into(&mut out, segment);
    }
    Ok(out)
}

pub fn trim_trailing_slashes(value: &str) -> &str {
    value.trim_end_matches('/')
}

pub fn append_query(url: &mut String, query: &[(&str, Option<String>)]) {
    let mut first = !url.contains('?');
    for (key, value) in query {
        let Some(value) = value else {
            continue;
        };
        url.push(if first { '?' } else { '&' });
        first = false;
        form_encode_into(url, key);
        url.push('=');
        form_encode_into(url, value);
    }
}

pub fn build_url(base_url: &str, path: &str, query: &[(&str, Option<String>)]) -> String {
    let base = trim_trailing_slashes(base_url);
    let mut url = String::with_capacity(base.len() + path.len() + 32);
    url.push_str(base);
    url.push_str(path);
    append_query(&mut url, query);
    url
}
