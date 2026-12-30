use super::QueryRequest;
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};

#[derive(Debug, Clone, PartialEq, Serialize)]
#[serde(transparent)]
pub struct FilterNode(Value);

pub struct Filter;

macro_rules! comparisons {
    ($($name:ident => $op:literal),+ $(,)?) => {$(
        pub fn $name(field: impl Into<String>, value: impl Into<Value>) -> FilterNode {
            FilterNode(json!({"field":field.into(),"op":$op,"value":value.into()}))
        }
    )+};
}

impl Filter {
    comparisons!(
        eq => "Eq", neq => "Neq", gte => "Gte", lte => "Lte", gt => "Gt", lt => "Lt",
        contains => "Contains", starts_with => "StartsWith", ends_with => "EndsWith",
    );
    pub fn is_null(field: impl Into<String>) -> FilterNode {
        FilterNode(json!({"field":field.into(),"op":"IsNull"}))
    }
    pub fn is_not_null(field: impl Into<String>) -> FilterNode {
        FilterNode(json!({"field":field.into(),"op":"IsNull","value":false}))
    }
    pub fn exists(field: impl Into<String>, present: bool) -> FilterNode {
        FilterNode(json!({"field":field.into(),"op":"Exists","value":present}))
    }
    pub fn in_list(
        field: impl Into<String>,
        values: impl IntoIterator<Item = impl Into<Value>>,
    ) -> FilterNode {
        FilterNode(
            json!({"field":field.into(),"op":"In","value":values.into_iter().map(Into::into).collect::<Vec<Value>>()}),
        )
    }
    pub fn not_in(
        field: impl Into<String>,
        values: impl IntoIterator<Item = impl Into<Value>>,
    ) -> FilterNode {
        FilterNode(
            json!({"field":field.into(),"op":"NotIn","value":values.into_iter().map(Into::into).collect::<Vec<Value>>()}),
        )
    }
    pub fn and(nodes: impl IntoIterator<Item = FilterNode>) -> FilterNode {
        FilterNode(json!({"op":"And","children":nodes.into_iter().collect::<Vec<_>>()}))
    }
    pub fn or(nodes: impl IntoIterator<Item = FilterNode>) -> FilterNode {
        FilterNode(json!({"op":"Or","children":nodes.into_iter().collect::<Vec<_>>()}))
    }
}

impl From<FilterNode> for Value {
    fn from(node: FilterNode) -> Self {
        node.0
    }
}

#[derive(Debug, Copy, Clone, PartialEq, Eq, Serialize)]
pub enum SortDirection {
    Asc,
    Desc,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
pub struct SortSpec {
    pub field: String,
    pub direction: SortDirection,
}

impl SortSpec {
    pub fn asc(field: impl Into<String>) -> Self {
        Self {
            field: field.into(),
            direction: SortDirection::Asc,
        }
    }
    pub fn desc(field: impl Into<String>) -> Self {
        Self {
            field: field.into(),
            direction: SortDirection::Desc,
        }
    }
}

impl QueryRequest {
    pub fn filter(self, node: FilterNode) -> Self {
        self.where_filter(node.into())
    }
    pub fn order_by(mut self, spec: SortSpec) -> Self {
        let mut specs = match self.sort.take() {
            Some(Value::Array(values)) => values,
            Some(value) => vec![value],
            None => Vec::new(),
        };
        specs.push(json!(spec));
        self.sort(Value::Array(specs))
    }
}

#[derive(Debug, Clone, Default, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct SearchRequest {
    pub query: String,
    #[serde(rename = "where", skip_serializing_if = "Option::is_none")]
    pub filter: Option<FilterNode>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub limit: Option<u32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub offset: Option<u32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub include_total: Option<bool>,
}
impl SearchRequest {
    pub fn new(query: impl Into<String>) -> Self {
        Self {
            query: query.into(),
            ..Self::default()
        }
    }
    pub fn filter(mut self, node: FilterNode) -> Self {
        self.filter = Some(node);
        self
    }
    pub fn limit(mut self, limit: u32) -> Self {
        self.limit = Some(limit);
        self
    }
    pub fn offset(mut self, offset: u32) -> Self {
        self.offset = Some(offset);
        self
    }
    pub fn total(mut self, total: bool) -> Self {
        self.include_total = Some(total);
        self
    }
}

#[derive(Debug, Copy, Clone, PartialEq, Eq, Serialize)]
pub enum AggregateFunction {
    Count,
    Sum,
    Avg,
    Min,
    Max,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
pub struct AggregateMetric {
    #[serde(rename = "as")]
    pub alias: String,
    pub function: AggregateFunction,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub field: Option<String>,
}

impl AggregateMetric {
    pub fn new(alias: impl Into<String>, function: AggregateFunction, field: Option<&str>) -> Self {
        Self {
            alias: alias.into(),
            function,
            field: field.map(str::to_owned),
        }
    }
    pub fn count(alias: impl Into<String>) -> Self {
        Self::new(alias, AggregateFunction::Count, None)
    }
}

#[derive(Debug, Clone, Default, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct AggregateRequest {
    #[serde(rename = "where", skip_serializing_if = "Option::is_none")]
    pub filter: Option<FilterNode>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub group_by: Vec<String>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub metrics: Vec<AggregateMetric>,
}
impl AggregateRequest {
    pub fn new() -> Self {
        Self::default()
    }
    pub fn filter(mut self, node: FilterNode) -> Self {
        self.filter = Some(node);
        self
    }
    pub fn group_by(mut self, fields: impl IntoIterator<Item = impl Into<String>>) -> Self {
        self.group_by = fields.into_iter().map(Into::into).collect();
        self
    }
    pub fn metric(mut self, metric: AggregateMetric) -> Self {
        self.metrics.push(metric);
        self
    }
}
#[derive(Debug, Clone, PartialEq, Deserialize)]
pub struct AggregateResponse<Row> {
    pub rows: Vec<Row>,
}

#[derive(Debug, Clone, PartialEq, Serialize)]
pub struct VectorSearchRequest {
    pub field: String,
    pub vector: Vec<f64>,
    #[serde(rename = "where", skip_serializing_if = "Option::is_none")]
    pub filter: Option<FilterNode>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub limit: Option<u32>,
}

impl VectorSearchRequest {
    pub fn new(field: impl Into<String>, vector: impl Into<Vec<f64>>) -> Self {
        Self {
            field: field.into(),
            vector: vector.into(),
            filter: None,
            limit: None,
        }
    }
    pub fn filter(mut self, node: FilterNode) -> Self {
        self.filter = Some(node);
        self
    }
    pub fn limit(mut self, n: u32) -> Self {
        self.limit = Some(n);
        self
    }
}

#[derive(Debug, Clone, PartialEq, Deserialize)]
pub struct VectorSearchHit {
    pub id: String,
    pub score: f64,
}

#[derive(Debug, Clone, PartialEq, Deserialize)]
pub struct VectorSearchResponse {
    pub items: Vec<VectorSearchHit>,
}
