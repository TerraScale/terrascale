use crate::collection::SearchOptions;
use crate::enums::SortDirection;
use crate::error::{SdkError, SdkResult};
use crate::filter::{format_u64_buf, write_filter_canonical, FilterNode};
use crate::models::{IncludeSpec, QueryRequest, SortSpec};

const MAX_GET_QUERY_BYTES: usize = 2048;

pub(crate) type QueryPairs = Vec<(&'static str, Option<String>)>;

#[inline]
fn fmt_u32(value: u32) -> String {
    let mut buf = [0u8; 20];
    let slice = format_u64_buf(u64::from(value), &mut buf);
    std::str::from_utf8(slice).unwrap_or_default().to_owned()
}

#[inline]
fn fmt_bool(value: bool) -> String {
    String::from(if value { "true" } else { "false" })
}

pub(crate) fn canonical_filter_json(filter: &FilterNode) -> SdkResult<String> {
    let mut buf = Vec::with_capacity(128);
    write_filter_canonical(&mut buf, filter)?;
    String::from_utf8(buf).map_err(|e| SdkError::invalid_request(format!("Failed to serialize filter: {e}")))
}

fn shorthand_field_valid(value: &str) -> bool {
    !value.is_empty() && !value.contains(',') && value.trim() == value
}

fn shorthand_select(fields: Option<&[String]>) -> Option<Option<String>> {
    let Some(fields) = fields.filter(|slice| !slice.is_empty()) else {
        return Some(None);
    };
    let mut cap = fields.len().saturating_sub(1);
    for field in fields {
        if !shorthand_field_valid(field) {
            return None;
        }
        cap += field.len();
    }
    let mut out = String::with_capacity(cap);
    for (i, field) in fields.iter().enumerate() {
        if i > 0 {
            out.push(',');
        }
        out.push_str(field);
    }
    Some(Some(out))
}

fn shorthand_sort(sorts: &[SortSpec]) -> Option<Option<String>> {
    if sorts.is_empty() {
        return Some(None);
    }
    let mut cap = sorts.len().saturating_sub(1);
    for spec in sorts {
        let field = spec.field.as_ref();
        if !shorthand_field_valid(field) || field.starts_with('-') || field.starts_with('+') {
            return None;
        }
        cap += field.len() + usize::from(spec.direction == Some(SortDirection::Desc));
    }
    let mut out = String::with_capacity(cap);
    for (i, spec) in sorts.iter().enumerate() {
        if i > 0 {
            out.push(',');
        }
        if spec.direction == Some(SortDirection::Desc) {
            out.push('-');
        }
        out.push_str(spec.field.as_ref());
    }
    Some(Some(out))
}

fn shorthand_include(specs: &[IncludeSpec]) -> Option<Option<String>> {
    if specs.is_empty() {
        return Some(None);
    }
    let mut cap = specs.len().saturating_sub(1);
    for spec in specs {
        let has_alias = spec.alias.as_deref().is_some_and(|a| !a.is_empty());
        let has_sort = spec.sort.as_ref().is_some_and(|s| !s.is_empty());
        let has_nested = spec.include.as_ref().is_some_and(|i| !i.is_empty());
        if has_alias || spec.filter.is_some() || has_sort || spec.limit.is_some() || has_nested {
            return None;
        }
        if !shorthand_field_valid(&spec.relation) {
            return None;
        }
        cap += spec.relation.len();
    }
    let mut out = String::with_capacity(cap);
    for (i, spec) in specs.iter().enumerate() {
        if i > 0 {
            out.push(',');
        }
        out.push_str(&spec.relation);
    }
    Some(Some(out))
}

fn form_encoded_len(value: &str) -> usize {
    value
        .bytes()
        .map(|byte| {
            if byte.is_ascii_alphanumeric() || matches!(byte, b'*' | b'.' | b'_' | b'-' | b' ') {
                1
            } else {
                3
            }
        })
        .sum()
}

fn query_encoded_len(pairs: &[(&'static str, Option<String>)]) -> usize {
    let mut total = 0usize;
    let mut first = true;
    for (key, value) in pairs {
        let Some(value) = value else {
            continue;
        };
        if !first {
            total += 1;
        }
        first = false;
        total += form_encoded_len(key) + 1 + form_encoded_len(value);
    }
    total
}

fn push_opt(pairs: &mut QueryPairs, key: &'static str, value: Option<String>) {
    if value.is_some() {
        pairs.push((key, value));
    }
}

pub(crate) fn canonical_query_params(request: &QueryRequest) -> SdkResult<Option<QueryPairs>> {
    let Some(include) = shorthand_include(&request.include) else {
        return Ok(None);
    };
    let Some(select) = shorthand_select(request.select.as_deref()) else {
        return Ok(None);
    };
    let Some(sort) = shorthand_sort(&request.sort) else {
        return Ok(None);
    };
    let mut pairs = Vec::with_capacity(8);
    push_opt(&mut pairs, "cursor", request.cursor.as_deref().filter(|c| !c.is_empty()).map(str::to_owned));
    push_opt(&mut pairs, "include", include);
    push_opt(&mut pairs, "includeTotal", request.include_total.map(fmt_bool));
    push_opt(&mut pairs, "limit", request.limit.map(fmt_u32));
    push_opt(&mut pairs, "offset", request.offset.map(fmt_u32));
    push_opt(&mut pairs, "select", select);
    push_opt(&mut pairs, "sort", sort);
    if let Some(filter) = request.filter.as_ref() {
        pairs.push(("where", Some(canonical_filter_json(filter)?)));
    }
    if query_encoded_len(&pairs) > MAX_GET_QUERY_BYTES {
        return Ok(None);
    }
    Ok(Some(pairs))
}

pub(crate) fn canonical_search_params(
    query: &str,
    options: Option<&SearchOptions>,
    ids_only: bool,
) -> SdkResult<Option<QueryPairs>> {
    let include = match options {
        Some(opts) => match shorthand_include(&opts.include) {
            Some(value) => value,
            None => return Ok(None),
        },
        None => None,
    };
    let select = match options {
        Some(opts) => match shorthand_select(Some(&opts.select)) {
            Some(value) => value,
            None => return Ok(None),
        },
        None => None,
    };
    if options.is_some_and(|o| o.vector.is_some()) {
        return Ok(None);
    }
    let languages = options
        .filter(|o| !o.languages.is_empty())
        .map(|o| o.languages.iter().map(|language| language.as_str()).collect::<Vec<_>>().join(","));
    let mut pairs = Vec::with_capacity(11);
    push_opt(&mut pairs, "idsOnly", ids_only.then(|| String::from("true")));
    push_opt(&mut pairs, "include", include);
    push_opt(&mut pairs, "includeTotal", options.and_then(|o| o.include_total).map(fmt_bool));
    push_opt(&mut pairs, "languages", languages);
    push_opt(&mut pairs, "limit", options.and_then(|o| o.limit).map(fmt_u32));
    push_opt(&mut pairs, "match", options.and_then(|o| o.matching).map(|v| v.as_str().to_owned()));
    push_opt(&mut pairs, "offset", options.and_then(|o| o.offset).map(fmt_u32));
    pairs.push(("q", Some(query.to_owned())));
    push_opt(&mut pairs, "scores", options.is_some_and(|o| o.scores).then(|| String::from("true")));
    push_opt(&mut pairs, "select", select);
    if let Some(filter) = options.and_then(|o| o.filter.as_ref()) {
        pairs.push(("where", Some(canonical_filter_json(filter)?)));
    }
    if query_encoded_len(&pairs) > MAX_GET_QUERY_BYTES {
        return Ok(None);
    }
    Ok(Some(pairs))
}

pub(crate) fn canonical_count_params(filter: Option<&FilterNode>) -> SdkResult<Option<QueryPairs>> {
    let Some(filter) = filter else {
        return Ok(Some(Vec::new()));
    };
    let pairs = vec![("where", Some(canonical_filter_json(filter)?))];
    if query_encoded_len(&pairs) > MAX_GET_QUERY_BYTES {
        return Ok(None);
    }
    Ok(Some(pairs))
}
