use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::borrow::Cow;

use crate::enums::FilterOp;
use crate::expr::Expr;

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
