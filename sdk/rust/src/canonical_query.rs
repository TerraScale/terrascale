use crate::collection::SearchOptions;
use crate::error::{SdkError, SdkResult};
use crate::filter::FilterNode;
use crate::models::{IncludeSpec, QueryRequest, SortSpec};

const MAX_GET_QUERY_BYTES: usize = 2048;

pub(crate) type QueryPairs = Vec<(&'static str, Option<String>)>;

pub(crate) fn canonical_filter_json(filter: &FilterNode) -> SdkResult<String> {
    let value = serde_json::to_value(filter)
        .map_err(|e| SdkError::invalid_request(format!("Failed to serialize filter: {e}")))?;
    serde_json::to_string(&value)
        .map_err(|e| SdkError::invalid_request(format!("Failed to serialize filter: {e}")))
}

fn shorthand_field_valid(value: &str) -> bool {
    !value.is_empty() && !value.contains(',') && value.trim() == value
}

fn shorthand_select(fields: Option<&[String]>) -> Option<Option<String>> {
    let Some(fields) = fields.filter(|slice| !slice.is_empty()) else {
        return Some(None);
    };
    if fields.iter().any(|field| !shorthand_field_valid(field)) {
        return None;
    }
    Some(Some(fields.join(",")))
}

fn shorthand_sort(sorts: &[SortSpec]) -> Option<Option<String>> {
    if sorts.is_empty() {
        return Some(None);
    }
    let mut parts = Vec::with_capacity(sorts.len());
    for spec in sorts {
        let field = spec.field.as_ref();
        if !shorthand_field_valid(field) || field.starts_with('-') || field.starts_with('+') {
            return None;
        }
        parts.push(spec.shorthand());
    }
    Some(Some(parts.join(",")))
}

fn shorthand_include(specs: &[IncludeSpec]) -> Option<Option<String>> {
    if specs.is_empty() {
        return Some(None);
    }
    let mut parts = Vec::with_capacity(specs.len());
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
        parts.push(spec.relation.as_str());
    }
    Some(Some(parts.join(",")))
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
    push_opt(&mut pairs, "includeTotal", request.include_total.map(|v| v.to_string()));
    push_opt(&mut pairs, "limit", request.limit.map(|v| v.to_string()));
    push_opt(&mut pairs, "offset", request.offset.map(|v| v.to_string()));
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
    let mut pairs = Vec::with_capacity(7);
    push_opt(&mut pairs, "include", include);
    push_opt(&mut pairs, "includeTotal", options.and_then(|o| o.include_total).map(|v| v.to_string()));
    push_opt(&mut pairs, "limit", options.and_then(|o| o.limit).map(|v| v.to_string()));
    push_opt(&mut pairs, "offset", options.and_then(|o| o.offset).map(|v| v.to_string()));
    pairs.push(("q", Some(query.to_owned())));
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
