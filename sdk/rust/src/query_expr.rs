use serde::{Deserialize, Serialize};
use serde_json::{Map, Value};

use crate::enums::{AggregateFunction, SortDirection};
use crate::error::{SdkError, SdkResult};
use crate::expr::Expr;
use crate::filter::FieldName;
use crate::models::{QueryRequest, SortSpec};

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(untagged)]
#[non_exhaustive]
pub enum SelectEntry {
    Field(String),
    #[non_exhaustive]
    Computed {
        #[serde(rename = "as")]
        alias: String,
        expr: Expr,
    },
}

impl SelectEntry {
    pub fn field(name: impl Into<String>) -> Self {
        Self::Field(name.into())
    }

    pub fn computed(alias: impl Into<String>, expr: Expr) -> Self {
        Self::Computed { alias: alias.into(), expr }
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(untagged)]
#[non_exhaustive]
pub enum AggregateGroup {
    Field(String),
    #[non_exhaustive]
    Computed {
        #[serde(rename = "as")]
        alias: String,
        expr: Expr,
    },
}

impl AggregateGroup {
    pub fn field(name: impl Into<String>) -> Self {
        Self::Field(name.into())
    }

    pub fn computed(alias: impl Into<String>, expr: Expr) -> Self {
        Self::Computed { alias: alias.into(), expr }
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
#[non_exhaustive]
pub struct SortEntry {
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub field: Option<FieldName>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub expr: Option<Expr>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub direction: Option<SortDirection>,
}

impl SortEntry {
    pub fn field(field: impl Into<FieldName>, direction: SortDirection) -> Self {
        Self { field: Some(field.into()), expr: None, direction: Some(direction) }
    }

    pub fn expr(expr: Expr, direction: SortDirection) -> Self {
        Self { field: None, expr: Some(expr), direction: Some(direction) }
    }
}

impl From<SortSpec> for SortEntry {
    fn from(spec: SortSpec) -> Self {
        Self { field: Some(spec.field), expr: None, direction: spec.direction }
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
#[non_exhaustive]
pub struct AggregateExprMetric {
    #[serde(rename = "as")]
    pub alias: String,
    pub function: AggregateFunction,
    pub expr: Expr,
}

impl AggregateExprMetric {
    pub fn new(alias: impl Into<String>, function: AggregateFunction, expr: Expr) -> Self {
        Self { alias: alias.into(), function, expr }
    }
}

#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub(crate) struct QueryExpressions {
    pub(crate) select: Option<Vec<SelectEntry>>,
    pub(crate) sort: Option<Vec<SortEntry>>,
}

impl QueryExpressions {
    pub(crate) fn is_empty(&self) -> bool {
        self.select.is_none() && self.sort.is_none()
    }

    pub(crate) fn push_select(&mut self, request: &QueryRequest, entry: SelectEntry) {
        let entries = self
            .select
            .get_or_insert_with(|| request.select.iter().flatten().cloned().map(SelectEntry::Field).collect());
        entries.push(entry);
    }

    pub(crate) fn replace_select_fields(&mut self, request: &QueryRequest) {
        let Some(entries) = self.select.take() else {
            return;
        };
        let mut next: Vec<SelectEntry> = request.select.iter().flatten().cloned().map(SelectEntry::Field).collect();
        next.extend(entries.into_iter().filter(|entry| matches!(entry, SelectEntry::Computed { .. })));
        self.select = Some(next);
    }

    pub(crate) fn push_sort(&mut self, request: &QueryRequest, entry: SortEntry) {
        let entries = self.sort.get_or_insert_with(|| request.sort.iter().cloned().map(SortEntry::from).collect());
        entries.push(entry);
    }

    pub(crate) fn follow_sort(&mut self, spec: &SortSpec) {
        if let Some(entries) = self.sort.as_mut() {
            entries.push(SortEntry::from(spec.clone()));
        }
    }

    pub(crate) fn encode(&self, request: &QueryRequest) -> SdkResult<Vec<u8>> {
        if self.is_empty() {
            return request.encode();
        }
        let mut body = object(request)?;
        if let Some(select) = self.select.as_ref() {
            body.insert("select".to_owned(), to_value(select)?);
        }
        if let Some(sort) = self.sort.as_ref() {
            body.insert("sort".to_owned(), to_value(sort)?);
        }
        serde_json::to_vec(&body).map_err(|e| SdkError::invalid_request(format!("Failed to serialize request body: {e}")))
    }
}

pub(crate) fn to_value<V: Serialize + ?Sized>(value: &V) -> SdkResult<Value> {
    serde_json::to_value(value).map_err(|e| SdkError::invalid_request(format!("Failed to serialize request body: {e}")))
}

pub(crate) fn object<V: Serialize + ?Sized>(value: &V) -> SdkResult<Map<String, Value>> {
    match to_value(value)? {
        Value::Object(map) => Ok(map),
        Value::Null | Value::Bool(_) | Value::Number(_) | Value::String(_) | Value::Array(_) => {
            Err(SdkError::invalid_request("Failed to serialize request body: expected a JSON object."))
        }
    }
}
