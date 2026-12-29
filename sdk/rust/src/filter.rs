use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::borrow::Cow;

use crate::enums::FilterOp;
use crate::error::{SdkError, SdkResult};
use crate::expr::Expr;

const DIGITS: &[u8; 200] = b"\
0001020304050607080910111213141516171819\
2021222324252627282930313233343536373839\
4041424344454647484950515253545556575859\
6061626364656667686970717273747576777879\
8081828384858687888990919293949596979899";
const HEX_LOWER: &[u8; 16] = b"0123456789abcdef";

#[inline]
pub(crate) fn format_u64_buf(mut value: u64, buf: &mut [u8; 20]) -> &[u8] {
    if value < 10 {
        buf[19] = b'0' + value as u8;
        return &buf[19..];
    }
    if value < 100 {
        let rem = (value * 2) as usize;
        if let Some(src) = DIGITS.get(rem..rem + 2) {
            buf[18..20].copy_from_slice(src);
        }
        return &buf[18..];
    }
    let mut pos = 20usize;
    while value >= 100 {
        let rem = ((value % 100) * 2) as usize;
        value /= 100;
        pos -= 2;
        if let (Some(dst), Some(src)) = (buf.get_mut(pos..pos + 2), DIGITS.get(rem..rem + 2)) {
            dst.copy_from_slice(src);
        }
    }
    if value >= 10 {
        let rem = (value * 2) as usize;
        pos -= 2;
        if let (Some(dst), Some(src)) = (buf.get_mut(pos..pos + 2), DIGITS.get(rem..rem + 2)) {
            dst.copy_from_slice(src);
        }
    } else {
        pos -= 1;
        if let Some(dst) = buf.get_mut(pos) {
            *dst = b'0' + value as u8;
        }
    }
    buf.get(pos..).unwrap_or(&[])
}

#[inline]
pub(crate) fn write_u64(out: &mut Vec<u8>, value: u64) {
    if value < 10 {
        out.push(b'0' + value as u8);
        return;
    }
    if value < 100 {
        let rem = (value * 2) as usize;
        if let Some(src) = DIGITS.get(rem..rem + 2) {
            out.extend_from_slice(src);
        }
        return;
    }
    let mut buf = [0u8; 20];
    out.extend_from_slice(format_u64_buf(value, &mut buf));
}

#[inline]
pub(crate) fn write_i64(out: &mut Vec<u8>, value: i64) {
    if value < 0 {
        out.push(b'-');
    }
    write_u64(out, value.unsigned_abs());
}

#[inline]
pub(crate) fn write_u32(out: &mut Vec<u8>, value: u32) {
    write_u64(out, u64::from(value));
}

#[inline]
pub(crate) fn write_json_str(out: &mut Vec<u8>, value: &str) {
    let bytes = value.as_bytes();
    out.push(b'"');
    let Some(first_escape) = bytes.iter().position(|&b| b < 0x20 || b == b'"' || b == b'\\') else {
        out.extend_from_slice(bytes);
        out.push(b'"');
        return;
    };
    if let Some(head) = bytes.get(..first_escape) {
        out.extend_from_slice(head);
    }
    let mut start = first_escape;
    for (offset, &b) in bytes.get(first_escape..).unwrap_or(&[]).iter().enumerate() {
        let i = first_escape + offset;
        if b < 0x20 || b == b'"' || b == b'\\' {
            if let Some(slice) = bytes.get(start..i) {
                out.extend_from_slice(slice);
            }
            match b {
                b'"' => out.extend_from_slice(b"\\\""),
                b'\\' => out.extend_from_slice(b"\\\\"),
                0x08 => out.extend_from_slice(b"\\b"),
                0x0c => out.extend_from_slice(b"\\f"),
                b'\n' => out.extend_from_slice(b"\\n"),
                b'\r' => out.extend_from_slice(b"\\r"),
                b'\t' => out.extend_from_slice(b"\\t"),
                other => {
                    let hi = HEX_LOWER.get(usize::from(other >> 4)).copied().unwrap_or(b'0');
                    let lo = HEX_LOWER.get(usize::from(other & 0x0f)).copied().unwrap_or(b'0');
                    out.extend_from_slice(&[b'\\', b'u', b'0', b'0', hi, lo]);
                }
            }
            start = i + 1;
        }
    }
    if let Some(tail) = bytes.get(start..) {
        out.extend_from_slice(tail);
    }
    out.push(b'"');
}

#[inline]
pub(crate) fn filter_op_json(op: FilterOp) -> &'static [u8] {
    match op {
        FilterOp::Eq => b"\"Eq\"",
        FilterOp::Neq => b"\"Neq\"",
        FilterOp::Gt => b"\"Gt\"",
        FilterOp::Gte => b"\"Gte\"",
        FilterOp::Lt => b"\"Lt\"",
        FilterOp::Lte => b"\"Lte\"",
        FilterOp::In => b"\"In\"",
        FilterOp::Contains => b"\"Contains\"",
        FilterOp::StartsWith => b"\"StartsWith\"",
        FilterOp::EndsWith => b"\"EndsWith\"",
        FilterOp::IsNull => b"\"IsNull\"",
        FilterOp::And => b"\"And\"",
        FilterOp::Or => b"\"Or\"",
        FilterOp::Not => b"\"Not\"",
        FilterOp::Relation => b"\"Relation\"",
        FilterOp::NotIn => b"\"NotIn\"",
        FilterOp::IContains => b"\"IContains\"",
        FilterOp::ArrayContains => b"\"ArrayContains\"",
        FilterOp::Exists => b"\"Exists\"",
    }
}

pub(crate) fn write_json_value(out: &mut Vec<u8>, value: &Value) -> SdkResult<()> {
    match value {
        Value::Null => out.extend_from_slice(b"null"),
        Value::Bool(true) => out.extend_from_slice(b"true"),
        Value::Bool(false) => out.extend_from_slice(b"false"),
        Value::Number(num) => {
            if let Some(u) = num.as_u64() {
                write_u64(out, u);
            } else if let Some(i) = num.as_i64() {
                write_i64(out, i);
            } else {
                serde_json::to_writer(&mut *out, num)
                    .map_err(|e| SdkError::invalid_request(format!("Failed to serialize filter: {e}")))?;
            }
        }
        Value::String(s) => write_json_str(out, s),
        Value::Array(items) => {
            out.push(b'[');
            for (i, item) in items.iter().enumerate() {
                if i > 0 {
                    out.push(b',');
                }
                write_json_value(out, item)?;
            }
            out.push(b']');
        }
        Value::Object(map) => {
            out.push(b'{');
            for (i, (k, v)) in map.iter().enumerate() {
                if i > 0 {
                    out.push(b',');
                }
                write_json_str(out, k);
                out.push(b':');
                write_json_value(out, v)?;
            }
            out.push(b'}');
        }
    }
    Ok(())
}

fn write_fields(out: &mut Vec<u8>, fields: &[FieldName]) {
    out.push(b'[');
    for (i, field) in fields.iter().enumerate() {
        if i > 0 {
            out.push(b',');
        }
        write_json_str(out, field.as_ref());
    }
    out.push(b']');
}

pub(crate) fn write_filter_node(out: &mut Vec<u8>, node: &FilterNode) -> SdkResult<()> {
    out.extend_from_slice(b"{\"op\":");
    out.extend_from_slice(filter_op_json(node.op));
    if let Some(field) = node.field.as_deref() {
        out.extend_from_slice(b",\"field\":");
        write_json_str(out, field);
    }
    if let Some(fields) = node.fields.as_deref() {
        out.extend_from_slice(b",\"fields\":");
        write_fields(out, fields);
    }
    if let Some(value) = node.value.as_ref() {
        out.extend_from_slice(b",\"value\":");
        write_json_value(out, value)?;
    }
    if let Some(children) = node.children.as_deref() {
        out.extend_from_slice(b",\"children\":[");
        for (i, child) in children.iter().enumerate() {
            if i > 0 {
                out.push(b',');
            }
            write_filter_node(out, child)?;
        }
        out.push(b']');
    }
    if let Some(name) = node.relation_name.as_deref() {
        out.extend_from_slice(b",\"relationName\":");
        write_json_str(out, name);
    }
    if let Some(filter) = node.relation_filter.as_deref() {
        out.extend_from_slice(b",\"relationFilter\":");
        write_filter_node(out, filter)?;
    }
    if let Some(args) = node.args.as_deref() {
        out.extend_from_slice(b",\"args\":");
        serde_json::to_writer(&mut *out, args)
            .map_err(|e| SdkError::invalid_request(format!("Failed to serialize filter: {e}")))?;
    }
    out.push(b'}');
    Ok(())
}

pub(crate) fn write_filter_canonical(out: &mut Vec<u8>, node: &FilterNode) -> SdkResult<()> {
    out.push(b'{');
    let mut first = true;
    let sep = |out: &mut Vec<u8>, first: &mut bool| {
        if !*first {
            out.push(b',');
        }
        *first = false;
    };
    if let Some(args) = node.args.as_deref() {
        sep(out, &mut first);
        out.extend_from_slice(b"\"args\":");
        let value = serde_json::to_value(args)
            .map_err(|e| SdkError::invalid_request(format!("Failed to serialize filter: {e}")))?;
        write_json_value(out, &value)?;
    }
    if let Some(children) = node.children.as_deref() {
        sep(out, &mut first);
        out.extend_from_slice(b"\"children\":[");
        for (i, child) in children.iter().enumerate() {
            if i > 0 {
                out.push(b',');
            }
            write_filter_canonical(out, child)?;
        }
        out.push(b']');
    }
    if let Some(field) = node.field.as_deref() {
        sep(out, &mut first);
        out.extend_from_slice(b"\"field\":");
        write_json_str(out, field);
    }
    if let Some(fields) = node.fields.as_deref() {
        sep(out, &mut first);
        out.extend_from_slice(b"\"fields\":");
        write_fields(out, fields);
    }
    sep(out, &mut first);
    out.extend_from_slice(b"\"op\":");
    out.extend_from_slice(filter_op_json(node.op));
    if let Some(filter) = node.relation_filter.as_deref() {
        out.extend_from_slice(b",\"relationFilter\":");
        write_filter_canonical(out, filter)?;
    }
    if let Some(name) = node.relation_name.as_deref() {
        out.extend_from_slice(b",\"relationName\":");
        write_json_str(out, name);
    }
    if let Some(value) = node.value.as_ref() {
        out.extend_from_slice(b",\"value\":");
        write_json_value(out, value)?;
    }
    out.push(b'}');
    Ok(())
}

pub type FieldName = Cow<'static, str>;

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[non_exhaustive]
#[serde(rename_all = "camelCase")]
pub struct FilterNode {
    pub op: FilterOp,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub field: Option<FieldName>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub fields: Option<Vec<FieldName>>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub value: Option<Value>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub children: Option<Vec<FilterNode>>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub relation_name: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub relation_filter: Option<Box<FilterNode>>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub args: Option<Vec<Expr>>,
}

impl FilterNode {
    pub fn new(op: FilterOp) -> Self {
        Self { op, field: None, fields: None, value: None, children: None, relation_name: None, relation_filter: None, args: None }
    }

    pub fn with_field(mut self, field: impl Into<FieldName>) -> Self {
        self.field = Some(field.into());
        self
    }

    pub fn with_fields<F>(mut self, fields: F) -> Self
    where
        F: IntoIterator,
        F::Item: Into<FieldName>,
    {
        self.fields = Some(fields.into_iter().map(Into::into).collect());
        self
    }

    pub fn with_value(mut self, value: impl Into<Value>) -> Self {
        self.value = Some(value.into());
        self
    }

    pub fn with_children(mut self, children: impl IntoIterator<Item = FilterNode>) -> Self {
        self.children = Some(children.into_iter().collect());
        self
    }

    pub fn with_relation(mut self, name: impl Into<String>, filter: Option<FilterNode>) -> Self {
        self.relation_name = Some(name.into());
        self.relation_filter = filter.map(Box::new);
        self
    }

    pub fn with_args(mut self, args: impl IntoIterator<Item = Expr>) -> Self {
        self.args = Some(args.into_iter().collect());
        self
    }

    fn leaf(op: FilterOp, field: impl Into<FieldName>, value: Option<Value>) -> Self {
        Self {
            op,
            field: Some(field.into()),
            fields: None,
            value,
            children: None,
            relation_name: None,
            relation_filter: None,
            args: None,
        }
    }

    fn group(op: FilterOp, children: Vec<FilterNode>) -> Self {
        Self {
            op,
            field: None,
            fields: None,
            value: None,
            children: Some(children),
            relation_name: None,
            relation_filter: None,
            args: None,
        }
    }

    pub fn and(self, other: FilterNode) -> FilterNode {
        combine(FilterOp::And, Some(self), other)
    }

    pub fn or(self, other: FilterNode) -> FilterNode {
        combine(FilterOp::Or, Some(self), other)
    }
}

pub fn combine(op: FilterOp, left: Option<FilterNode>, right: FilterNode) -> FilterNode {
    match left {
        None => right,
        Some(mut node) if node.op == op && node.children.is_some() => {
            if let Some(children) = node.children.as_mut() {
                children.push(right);
            }
            node
        }
        Some(node) => {
            let mut children = Vec::with_capacity(4);
            children.push(node);
            children.push(right);
            FilterNode::group(op, children)
        }
    }
}

fn list<I, V>(values: I) -> Value
where
    I: IntoIterator<Item = V>,
    V: Into<Value>,
{
    Value::Array(values.into_iter().map(Into::into).collect())
}

pub struct Filter;

impl Filter {
    pub fn eq(field: impl Into<FieldName>, value: impl Into<Value>) -> FilterNode {
        FilterNode::leaf(FilterOp::Eq, field, Some(value.into()))
    }

    pub fn neq(field: impl Into<FieldName>, value: impl Into<Value>) -> FilterNode {
        FilterNode::leaf(FilterOp::Neq, field, Some(value.into()))
    }

    pub fn gt(field: impl Into<FieldName>, value: impl Into<Value>) -> FilterNode {
        FilterNode::leaf(FilterOp::Gt, field, Some(value.into()))
    }

    pub fn gte(field: impl Into<FieldName>, value: impl Into<Value>) -> FilterNode {
        FilterNode::leaf(FilterOp::Gte, field, Some(value.into()))
    }

    pub fn lt(field: impl Into<FieldName>, value: impl Into<Value>) -> FilterNode {
        FilterNode::leaf(FilterOp::Lt, field, Some(value.into()))
    }

    pub fn lte(field: impl Into<FieldName>, value: impl Into<Value>) -> FilterNode {
        FilterNode::leaf(FilterOp::Lte, field, Some(value.into()))
    }

    pub fn in_list<I, V>(field: impl Into<FieldName>, values: I) -> FilterNode
    where
        I: IntoIterator<Item = V>,
        V: Into<Value>,
    {
        FilterNode::leaf(FilterOp::In, field, Some(list(values)))
    }

    pub fn not_in<I, V>(field: impl Into<FieldName>, values: I) -> FilterNode
    where
        I: IntoIterator<Item = V>,
        V: Into<Value>,
    {
        FilterNode::leaf(FilterOp::NotIn, field, Some(list(values)))
    }

    pub fn in_groups<F, G, V>(fields: F, groups: G) -> FilterNode
    where
        F: IntoIterator,
        F::Item: Into<FieldName>,
        G: IntoIterator,
        G::Item: IntoIterator<Item = V>,
        V: Into<Value>,
    {
        Self::groups(FilterOp::In, fields, groups)
    }

    pub fn not_in_groups<F, G, V>(fields: F, groups: G) -> FilterNode
    where
        F: IntoIterator,
        F::Item: Into<FieldName>,
        G: IntoIterator,
        G::Item: IntoIterator<Item = V>,
        V: Into<Value>,
    {
        Self::groups(FilterOp::NotIn, fields, groups)
    }

    fn groups<F, G, V>(op: FilterOp, fields: F, groups: G) -> FilterNode
    where
        F: IntoIterator,
        F::Item: Into<FieldName>,
        G: IntoIterator,
        G::Item: IntoIterator<Item = V>,
        V: Into<Value>,
    {
        let tuples = groups.into_iter().map(|group| Value::Array(group.into_iter().map(Into::into).collect())).collect();
        FilterNode {
            op,
            field: None,
            fields: Some(fields.into_iter().map(Into::into).collect()),
            value: Some(Value::Array(tuples)),
            children: None,
            relation_name: None,
            relation_filter: None,
            args: None,
        }
    }

    pub fn contains(field: impl Into<FieldName>, value: impl Into<String>) -> FilterNode {
        FilterNode::leaf(FilterOp::Contains, field, Some(Value::String(value.into())))
    }

    pub fn i_contains(field: impl Into<FieldName>, value: impl Into<String>) -> FilterNode {
        FilterNode::leaf(FilterOp::IContains, field, Some(Value::String(value.into())))
    }

    pub fn starts_with(field: impl Into<FieldName>, value: impl Into<String>) -> FilterNode {
        FilterNode::leaf(FilterOp::StartsWith, field, Some(Value::String(value.into())))
    }

    pub fn ends_with(field: impl Into<FieldName>, value: impl Into<String>) -> FilterNode {
        FilterNode::leaf(FilterOp::EndsWith, field, Some(Value::String(value.into())))
    }

    pub fn array_contains(field: impl Into<FieldName>, value: impl Into<Value>) -> FilterNode {
        FilterNode::leaf(FilterOp::ArrayContains, field, Some(value.into()))
    }

    pub fn exists(field: impl Into<FieldName>, present: bool) -> FilterNode {
        FilterNode::leaf(FilterOp::Exists, field, Some(Value::Bool(present)))
    }

    pub fn is_null(field: impl Into<FieldName>) -> FilterNode {
        FilterNode::leaf(FilterOp::IsNull, field, None)
    }

    pub fn is_not_null(field: impl Into<FieldName>) -> FilterNode {
        FilterNode::leaf(FilterOp::IsNull, field, Some(Value::Bool(false)))
    }

    pub fn and(nodes: impl IntoIterator<Item = FilterNode>) -> FilterNode {
        FilterNode::group(FilterOp::And, nodes.into_iter().collect())
    }

    pub fn or(nodes: impl IntoIterator<Item = FilterNode>) -> FilterNode {
        FilterNode::group(FilterOp::Or, nodes.into_iter().collect())
    }

    pub fn not(node: FilterNode) -> FilterNode {
        FilterNode::group(FilterOp::Not, vec![node])
    }

    pub fn relation(name: impl Into<String>, filter: Option<FilterNode>) -> FilterNode {
        FilterNode {
            op: FilterOp::Relation,
            field: None,
            fields: None,
            value: None,
            children: None,
            relation_name: Some(name.into()),
            relation_filter: filter.map(Box::new),
            args: None,
        }
    }

    pub fn args(op: FilterOp, args: impl IntoIterator<Item = Expr>) -> FilterNode {
        FilterNode::new(op).with_args(args)
    }

    pub fn condition(condition: Expr) -> FilterNode {
        Self::args(FilterOp::And, [condition])
    }

    pub fn compare(op: FilterOp, left: Expr, right: Expr) -> FilterNode {
        Self::args(op, [left, right])
    }

    pub fn compare_fields(op: FilterOp, left: impl Into<FieldName>, right: impl Into<FieldName>) -> FilterNode {
        Self::compare(op, Expr::field(left), Expr::field(right))
    }

    pub fn between(field: impl Into<FieldName>, low: impl Into<Value>, high: impl Into<Value>) -> FilterNode {
        Self::condition(Expr::between(Expr::field(field), Expr::value(low), Expr::value(high)))
    }

    pub fn between_exprs(value: Expr, low: Expr, high: Expr) -> FilterNode {
        Self::condition(Expr::between(value, low, high))
    }

    pub fn is_empty(field: impl Into<FieldName>) -> FilterNode {
        Self::condition(Expr::is_empty(Expr::field(field)))
    }

    pub fn is_json_null(field: impl Into<FieldName>) -> FilterNode {
        Self::compare(FilterOp::Eq, Expr::type_of(Expr::field(field)), Expr::value("null"))
    }

    pub fn is_missing(field: impl Into<FieldName>) -> FilterNode {
        Self::compare(FilterOp::Eq, Expr::type_of(Expr::field(field)), Expr::value("missing"))
    }
}
