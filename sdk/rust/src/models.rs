use serde::{Deserialize, Serialize};
use serde_json::{Map, Value};

use crate::enums::{AggregateFunction, CollectionMode, FieldType, OnDeleteAction, SortDirection, TransactionOpKind};
use crate::error::{ErrorKind, SdkError, SdkResult};
use crate::expr::Expr;
use crate::filter::{FieldName, FilterNode};
use crate::query_expr::{object, AggregateExprMetric, AggregateGroup};

pub type JsonObject = Map<String, Value>;

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct StoredDocument<T = JsonObject> {
    pub id: String,
    #[serde(default)]
    pub created_at: String,
    #[serde(default)]
    pub updated_at: String,
    pub data: T,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub score: Option<f64>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct QueryResponse<T = JsonObject> {
    pub items: Vec<StoredDocument<T>>,
    #[serde(default)]
    pub total: i64,
    #[serde(default)]
    pub limit: i64,
    #[serde(default)]
    pub offset: i64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub next_cursor: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct BulkInsertResponse<T = JsonObject> {
    pub items: Vec<StoredDocument<T>>,
    #[serde(default)]
    pub count: i64,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct BulkWriteResponse {
    pub matched: i64,
    pub affected: i64,
    pub ids: Vec<String>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct DeletedResponse {
    pub id: String,
    pub deleted: bool,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct AggregateResponse {
    pub rows: Vec<JsonObject>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FieldDefinition {
    pub name: String,
    #[serde(rename = "type")]
    pub field_type: FieldType,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub required: Option<bool>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub unique: Option<bool>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub ref_collection: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub on_delete: Option<OnDeleteAction>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub default_value: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub searchable: Option<bool>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub min: Option<f64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub max: Option<f64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub min_length: Option<i64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub max_length: Option<i64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub allowed_values: Option<Vec<String>>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RelationDefinition {
    pub name: String,
    pub target_collection: String,
    pub local_field: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub target_field: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub many: Option<bool>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct IndexDefinition {
    pub name: String,
    pub fields: Vec<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub unique: Option<bool>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct CollectionDefinition {
    pub name: String,
    pub mode: CollectionMode,
    pub fields: Vec<FieldDefinition>,
    pub indexes: Vec<IndexDefinition>,
    pub relations: Vec<RelationDefinition>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CreateCollectionRequest {
    pub name: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub mode: Option<CollectionMode>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub fields: Vec<FieldDefinition>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub indexes: Vec<IndexDefinition>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub relations: Vec<RelationDefinition>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct IndexInfo {
    pub name: String,
    pub fields: Vec<String>,
    pub unique: bool,
    pub implicit: bool,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SortSpec {
    pub field: FieldName,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub direction: Option<SortDirection>,
}

impl SortSpec {
    pub fn asc(field: impl Into<FieldName>) -> Self {
        Self { field: field.into(), direction: Some(SortDirection::Asc) }
    }

    pub fn desc(field: impl Into<FieldName>) -> Self {
        Self { field: field.into(), direction: Some(SortDirection::Desc) }
    }

    pub fn parse(input: &str) -> Self {
        let text = input.trim();
        match text.strip_prefix('-') {
            Some(field) => Self::desc(field.to_owned()),
            None => Self::asc(text.strip_prefix('+').unwrap_or(text).to_owned()),
        }
    }

    pub fn shorthand(&self) -> String {
        match self.direction {
            Some(SortDirection::Desc) => format!("-{}", self.field),
            _ => self.field.to_string(),
        }
    }
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct IncludeSpec {
    pub relation: String,
    #[serde(default, rename = "as", skip_serializing_if = "Option::is_none")]
    pub alias: Option<String>,
    #[serde(default, rename = "where", skip_serializing_if = "Option::is_none")]
    pub filter: Option<FilterNode>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub sort: Option<Vec<SortSpec>>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub limit: Option<u32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub include: Option<Vec<IncludeSpec>>,
}

impl IncludeSpec {
    pub fn new(relation: impl Into<String>) -> Self {
        Self { relation: relation.into(), ..Self::default() }
    }
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct QueryRequest {
    #[serde(default, rename = "where", skip_serializing_if = "Option::is_none")]
    pub filter: Option<FilterNode>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub sort: Vec<SortSpec>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub include: Vec<IncludeSpec>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub select: Option<Vec<String>>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub limit: Option<u32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub offset: Option<u32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub cursor: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub include_total: Option<bool>,
}

impl QueryRequest {
    pub fn encode(&self) -> SdkResult<Vec<u8>> {
        serde_json::to_vec(self).map_err(|e| SdkError::invalid_request(format!("Failed to serialize request body: {e}")))
    }
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AggregateMetric {
    #[serde(rename = "as")]
    pub alias: String,
    pub function: AggregateFunction,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub field: Option<String>,
}

impl AggregateMetric {
    pub fn new(alias: impl Into<String>, function: AggregateFunction, field: Option<&str>) -> Self {
        Self { alias: alias.into(), function, field: field.map(str::to_owned) }
    }
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AggregateRequest {
    #[serde(default, rename = "where", skip_serializing_if = "Option::is_none")]
    pub filter: Option<FilterNode>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub group_by: Option<Vec<String>>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub metrics: Option<Vec<AggregateMetric>>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[non_exhaustive]
pub enum AggregateNumbers {
    Json,
    Text,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
#[non_exhaustive]
pub struct AggregateOptions {
    #[serde(skip_serializing_if = "std::ops::Not::not")]
    pub explain: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub numbers: Option<AggregateNumbers>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub group_by: Vec<AggregateGroup>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub metrics: Vec<AggregateExprMetric>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub having: Option<FilterNode>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub sort: Vec<SortSpec>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub limit: Option<u32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub cursor: Option<String>,
}

impl AggregateOptions {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn explain(mut self) -> Self {
        self.explain = true;
        self
    }

    pub fn numbers(mut self, numbers: AggregateNumbers) -> Self {
        self.numbers = Some(numbers);
        self
    }

    pub fn group(mut self, group: AggregateGroup) -> Self {
        self.group_by.push(group);
        self
    }

    pub fn group_expr(self, alias: impl Into<String>, expr: Expr) -> Self {
        self.group(AggregateGroup::computed(alias, expr))
    }

    pub fn metric_expr(mut self, alias: impl Into<String>, function: AggregateFunction, expr: Expr) -> Self {
        self.metrics.push(AggregateExprMetric::new(alias, function, expr));
        self
    }

    pub fn having(mut self, filter: FilterNode) -> Self {
        self.having = Some(filter);
        self
    }

    pub fn sort(mut self, name: impl Into<FieldName>, direction: SortDirection) -> Self {
        self.sort.push(SortSpec { field: name.into(), direction: Some(direction) });
        self
    }

    pub fn limit(mut self, limit: u32) -> Self {
        self.limit = Some(limit);
        self
    }

    pub fn cursor(mut self, cursor: Option<&str>) -> Self {
        self.cursor = cursor.filter(|c| !c.is_empty()).map(str::to_owned);
        self
    }
}

pub(crate) struct AggregateBody<'a> {
    pub(crate) request: &'a AggregateRequest,
    pub(crate) options: &'a AggregateOptions,
}

fn append(body: &mut JsonObject, key: &str, extra: Value) {
    match (body.get_mut(key), extra) {
        (Some(Value::Array(items)), Value::Array(more)) => items.extend(more),
        (_, extra) => {
            body.insert(key.to_owned(), extra);
        }
    }
}

impl AggregateBody<'_> {
    pub(crate) fn encode(&self) -> SdkResult<Value> {
        let mut body = object(self.request)?;
        for (key, value) in object(self.options)? {
            match key.as_str() {
                "groupBy" | "metrics" => append(&mut body, &key, value),
                _ => {
                    body.insert(key, value);
                }
            }
        }
        Ok(Value::Object(body))
    }
}

impl Serialize for AggregateBody<'_> {
    fn serialize<S: serde::Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        self.encode().map_err(|e| serde::ser::Error::custom(e.message))?.serialize(serializer)
    }
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
#[non_exhaustive]
pub struct QueryPlan {
    pub access: String,
    pub index: Option<String>,
    pub covering: bool,
    pub sorted: bool,
    pub warning: Option<String>,
    pub summary: String,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
#[non_exhaustive]
pub struct AggregateAnswer {
    pub rows: Vec<JsonObject>,
    #[serde(skip_serializing_if = "Option::is_none", deserialize_with = "answer_numbers")]
    pub numbers: Option<AggregateNumbers>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub plan: Option<QueryPlan>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub next_cursor: Option<String>,
}

fn answer_numbers<'de, D: serde::Deserializer<'de>>(deserializer: D) -> Result<Option<AggregateNumbers>, D::Error> {
    let raw = Option::<Value>::deserialize(deserializer)?;
    Ok(match raw.as_ref().and_then(Value::as_str) {
        Some("Json") => Some(AggregateNumbers::Json),
        Some("Text") => Some(AggregateNumbers::Text),
        Some(_) | None => None,
    })
}

const AGGREGATE_NUMBERS_IGNORED: &str = "The server ignored numbers: Text, so whole results could be rounded. Every server must run a version that supports it.";
const AGGREGATE_LIMIT_IGNORED: &str = "The server ignored limit and answered more rows. Every server must run a version that supports expressions.";
const AGGREGATE_EXPLAIN_IGNORED: &str = "The server ignored explain: true. Every server must run a version that supports it.";

impl AggregateOptions {
    pub(crate) fn check(&self, answer: AggregateAnswer) -> SdkResult<AggregateAnswer> {
        if self.numbers == Some(AggregateNumbers::Text) && answer.numbers != Some(AggregateNumbers::Text) {
            return Err(SdkError::new(ErrorKind::Parse, "aggregate_option_ignored", AGGREGATE_NUMBERS_IGNORED, None));
        }
        if self.explain && answer.plan.is_none() {
            return Err(SdkError::new(ErrorKind::Parse, "aggregate_option_ignored", AGGREGATE_EXPLAIN_IGNORED, None));
        }
        if self.limit.is_some_and(|limit| answer.rows.len() > limit as usize) {
            return Err(SdkError::new(ErrorKind::Parse, "aggregate_option_ignored", AGGREGATE_LIMIT_IGNORED, None));
        }
        Ok(answer)
    }
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SearchRequest {
    pub query: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub limit: Option<u32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub offset: Option<u32>,
    #[serde(default, rename = "where", skip_serializing_if = "Option::is_none")]
    pub filter: Option<FilterNode>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub include: Option<Vec<IncludeSpec>>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub select: Option<Vec<String>>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub include_total: Option<bool>,
    #[serde(default, rename = "match", skip_serializing_if = "Option::is_none")]
    pub matching: Option<SearchMatch>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub languages: Vec<SearchLanguage>,
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub scores: bool,
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub ids_only: bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub vector: Option<SearchVector>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum SearchMatch {
    All,
    Any,
}

impl SearchMatch {
    pub(crate) const fn as_str(self) -> &'static str {
        match self {
            Self::All => "all",
            Self::Any => "any",
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum SearchLanguage {
    #[serde(rename = "pt")]
    Portuguese,
    #[serde(rename = "en")]
    English,
}

impl SearchLanguage {
    pub(crate) const fn as_str(self) -> &'static str {
        match self {
            Self::Portuguese => "pt",
            Self::English => "en",
        }
    }
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
pub struct SearchVector {
    pub field: String,
    pub vector: Vec<f64>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
pub struct SearchHit {
    pub id: String,
    pub score: f64,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
pub struct SearchHits {
    pub items: Vec<SearchHit>,
    pub total: i64,
    pub limit: u32,
    pub offset: u32,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TransactionOperation {
    pub op: TransactionOpKind,
    pub collection: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub id: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub data: Option<Value>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TransactionRequest {
    pub operations: Vec<TransactionOperation>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TransactionResultItem {
    pub op: TransactionOpKind,
    pub collection: String,
    #[serde(default)]
    pub id: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub document: Option<StoredDocument>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub updated_at: Option<String>,
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub missing: bool,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct TransactionResponse {
    pub results: Vec<TransactionResultItem>,
}

#[derive(Debug, Clone, Copy, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum DatabaseConsistency {
    #[default]
    Eventual,
    Regional,
    Strong,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct DatabaseInfo {
    pub id: String,
    pub project_id: String,
    pub name: String,
    pub created_at: String,
    pub is_platform: bool,
    pub regions: Vec<String>,
    pub consistency: DatabaseConsistency,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub tenant: Option<crate::models_tenancy::TenantDatabaseBinding>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct DatabaseDetails {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub tenant: Option<crate::models_tenancy::TenantDatabaseBinding>,
    pub id: String,
    pub project_id: String,
    pub name: String,
    pub created_at: String,
    pub collection_count: i64,
    pub tier: String,
    pub hot: bool,
    pub local_bytes: i64,
    pub last_seq: i64,
    pub max_hlc: Value,
    pub restore_epoch: i64,
    pub consistency: DatabaseConsistency,
    pub regions: Vec<String>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct DatabaseStorageStatus {
    pub database_key: String,
    pub project_id: String,
    pub database_name: String,
    pub tier: String,
    pub tiering_enabled: bool,
    pub local_bytes: i64,
    pub last_seq: i64,
    pub max_hlc: Value,
    pub raw_bytes: i64,
    pub compressed_bytes: i64,
    pub raw_sha256: Option<String>,
    pub s3_key: Option<String>,
    pub last_evicted_at: Option<String>,
    pub last_evicted_node: Option<String>,
    pub restore_epoch: i64,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct EvictDatabaseResponse {
    pub database_key: String,
    pub database_name: String,
    pub tier: String,
    pub s3_key: String,
    pub last_seq: i64,
    pub max_hlc: Value,
    pub raw_bytes: i64,
    pub compressed_bytes: i64,
    pub raw_sha256: String,
    pub compressed_sha256: String,
    pub restore_epoch: i64,
    pub evicted_at: String,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct HydrateDatabaseResponse {
    pub database_key: String,
    pub database_name: String,
    pub tier: String,
    pub hydrated: bool,
    pub raw_bytes: i64,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct BackupInfo {
    pub format: String,
    pub chain_depth: i32,
    pub base_backup_id: Option<String>,
    pub parent_backup_id: Option<String>,
    pub id: String,
    pub project_id: String,
    pub database_name: String,
    pub database_key: String,
    pub status: String,
    pub storage_backend: String,
    pub object_key: String,
    pub raw_bytes: i64,
    pub compressed_bytes: i64,
    pub raw_sha256: Option<String>,
    pub compressed_sha256: Option<String>,
    pub last_seq: i64,
    pub max_hlc: Value,
    pub created_by_node: String,
    pub label: Option<String>,
    pub created_at: String,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct BackupSchedule {
    pub enabled: bool,
    pub interval_hours: i64,
    pub retention_count: i64,
    pub retention_days: i64,
    pub day_of_week: Option<String>,
    pub hour_utc: Option<i32>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct BackupList {
    pub items: Vec<BackupInfo>,
    pub schedule: Option<BackupSchedule>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct RestoreBackupResponse {
    pub backup_id: String,
    pub database_name: String,
    pub database_key: String,
    pub restore_epoch: i64,
    pub last_seq: i64,
    pub max_hlc: Value,
    pub raw_bytes: i64,
    pub raw_sha256: String,
    pub restored_by_node: String,
    pub restored_at: String,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct BucketInfo {
    pub id: String,
    pub project_id: String,
    pub name: String,
    pub created_at: String,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct ObjectInfo {
    pub id: String,
    pub bucket_id: String,
    pub key: String,
    pub content_type: String,
    pub size_bytes: i64,
    pub sha256: String,
    pub updated_at: String,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Page<T> {
    pub items: Vec<T>,
    #[serde(default)]
    pub next_cursor: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Deserialize)]
pub(crate) struct ItemsEnvelope<T> {
    pub items: Vec<T>,
}

#[derive(Debug, Clone, PartialEq, Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct PageEnvelope<T> {
    pub items: Vec<T>,
    #[serde(default)]
    pub next_cursor: Option<String>,
}

impl<T> From<PageEnvelope<T>> for Page<T> {
    fn from(envelope: PageEnvelope<T>) -> Self {
        Page { items: envelope.items, next_cursor: envelope.next_cursor.filter(|c| !c.is_empty()) }
    }
}
