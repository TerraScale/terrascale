use serde::{Deserialize, Serialize};

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DbInsertInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "database", skip_serializing_if = "Option::is_none")] pub database: Option<String>,
    #[serde(rename = "collection")] pub collection: String,
    #[serde(rename = "id", skip_serializing_if = "Option::is_none")] pub id: Option<String>,
    #[serde(rename = "data")] pub data: serde_json::Value,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DbInsertOutput {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "createdAt")] pub created_at: String,
    #[serde(rename = "updatedAt")] pub updated_at: String,
    #[serde(rename = "data")] pub data: serde_json::Value,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DbGetInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "database", skip_serializing_if = "Option::is_none")] pub database: Option<String>,
    #[serde(rename = "collection")] pub collection: String,
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "select", skip_serializing_if = "Option::is_none")] pub select: Option<Vec<String>>,
    #[serde(rename = "include", skip_serializing_if = "Option::is_none")] pub include: Option<Vec<serde_json::Value>>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DbGetOutputValue {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "createdAt")] pub created_at: String,
    #[serde(rename = "updatedAt")] pub updated_at: String,
    #[serde(rename = "data")] pub data: serde_json::Value,
}

pub type DbGetOutput = Option<DbGetOutputValue>;

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DbGetManyInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "database", skip_serializing_if = "Option::is_none")] pub database: Option<String>,
    #[serde(rename = "collection")] pub collection: String,
    #[serde(rename = "ids")] pub ids: Vec<String>,
    #[serde(rename = "select", skip_serializing_if = "Option::is_none")] pub select: Option<Vec<String>>,
    #[serde(rename = "include", skip_serializing_if = "Option::is_none")] pub include: Option<Vec<serde_json::Value>>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DbGetManyOutputItemValue {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "createdAt")] pub created_at: String,
    #[serde(rename = "updatedAt")] pub updated_at: String,
    #[serde(rename = "data")] pub data: serde_json::Value,
}

pub type DbGetManyOutput = Vec<Option<DbGetManyOutputItemValue>>;

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DbQueryInputSortItem {
    #[serde(rename = "field")] pub field: String,
    #[serde(rename = "direction", skip_serializing_if = "Option::is_none")] pub direction: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DbQueryInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "database", skip_serializing_if = "Option::is_none")] pub database: Option<String>,
    #[serde(rename = "collection")] pub collection: String,
    #[serde(rename = "select", skip_serializing_if = "Option::is_none")] pub select: Option<Vec<String>>,
    #[serde(rename = "include", skip_serializing_if = "Option::is_none")] pub include: Option<Vec<serde_json::Value>>,
    #[serde(rename = "where", skip_serializing_if = "Option::is_none")] pub r#where: Option<serde_json::Value>,
    #[serde(rename = "sort", skip_serializing_if = "Option::is_none")] pub sort: Option<Vec<DbQueryInputSortItem>>,
    #[serde(rename = "limit", skip_serializing_if = "Option::is_none")] pub limit: Option<i64>,
    #[serde(rename = "offset", skip_serializing_if = "Option::is_none")] pub offset: Option<i64>,
    #[serde(rename = "cursor", skip_serializing_if = "Option::is_none")] pub cursor: Option<String>,
    #[serde(rename = "total", skip_serializing_if = "Option::is_none")] pub total: Option<bool>,
    #[serde(rename = "includeTotal", skip_serializing_if = "Option::is_none")] pub include_total: Option<bool>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DbQueryOutputItemsItem {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "createdAt")] pub created_at: String,
    #[serde(rename = "updatedAt")] pub updated_at: String,
    #[serde(rename = "data")] pub data: serde_json::Value,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DbQueryOutput {
    #[serde(rename = "items")] pub items: Vec<DbQueryOutputItemsItem>,
    #[serde(rename = "total", skip_serializing_if = "Option::is_none")] pub total: Option<i64>,
    #[serde(rename = "limit")] pub limit: i64,
    #[serde(rename = "offset")] pub offset: i64,
    #[serde(rename = "nextCursor", skip_serializing_if = "Option::is_none")] pub next_cursor: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DbSearchInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "database", skip_serializing_if = "Option::is_none")] pub database: Option<String>,
    #[serde(rename = "collection")] pub collection: String,
    #[serde(rename = "query")] pub query: String,
    #[serde(rename = "select", skip_serializing_if = "Option::is_none")] pub select: Option<Vec<String>>,
    #[serde(rename = "include", skip_serializing_if = "Option::is_none")] pub include: Option<Vec<serde_json::Value>>,
    #[serde(rename = "where", skip_serializing_if = "Option::is_none")] pub r#where: Option<serde_json::Value>,
    #[serde(rename = "limit", skip_serializing_if = "Option::is_none")] pub limit: Option<i64>,
    #[serde(rename = "offset", skip_serializing_if = "Option::is_none")] pub offset: Option<i64>,
    #[serde(rename = "includeTotal", skip_serializing_if = "Option::is_none")] pub include_total: Option<bool>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DbSearchOutputItemsItem {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "createdAt")] pub created_at: String,
    #[serde(rename = "updatedAt")] pub updated_at: String,
    #[serde(rename = "data")] pub data: serde_json::Value,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DbSearchOutput {
    #[serde(rename = "items")] pub items: Vec<DbSearchOutputItemsItem>,
    #[serde(rename = "total", skip_serializing_if = "Option::is_none")] pub total: Option<i64>,
    #[serde(rename = "limit")] pub limit: i64,
    #[serde(rename = "offset")] pub offset: i64,
    #[serde(rename = "nextCursor", skip_serializing_if = "Option::is_none")] pub next_cursor: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DbAggregateInputMetricsItem {
    #[serde(rename = "function")] pub function: String,
    #[serde(rename = "field", skip_serializing_if = "Option::is_none")] pub field: Option<String>,
    #[serde(rename = "expr", skip_serializing_if = "Option::is_none")] pub expr: Option<serde_json::Value>,
    #[serde(rename = "as")] pub r#as: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DbAggregateInputSortItem {
    #[serde(rename = "field")] pub field: String,
    #[serde(rename = "direction", skip_serializing_if = "Option::is_none")] pub direction: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DbAggregateInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "database", skip_serializing_if = "Option::is_none")] pub database: Option<String>,
    #[serde(rename = "collection")] pub collection: String,
    #[serde(rename = "where", skip_serializing_if = "Option::is_none")] pub r#where: Option<serde_json::Value>,
    #[serde(rename = "groupBy", skip_serializing_if = "Option::is_none")] pub group_by: Option<Vec<serde_json::Value>>,
    #[serde(rename = "metrics", skip_serializing_if = "Option::is_none")] pub metrics: Option<Vec<DbAggregateInputMetricsItem>>,
    #[serde(rename = "explain", skip_serializing_if = "Option::is_none")] pub explain: Option<bool>,
    #[serde(rename = "numbers", skip_serializing_if = "Option::is_none")] pub numbers: Option<String>,
    #[serde(rename = "having", skip_serializing_if = "Option::is_none")] pub having: Option<serde_json::Value>,
    #[serde(rename = "sort", skip_serializing_if = "Option::is_none")] pub sort: Option<Vec<DbAggregateInputSortItem>>,
    #[serde(rename = "limit", skip_serializing_if = "Option::is_none")] pub limit: Option<i64>,
    #[serde(rename = "cursor", skip_serializing_if = "Option::is_none")] pub cursor: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DbAggregateOutput {
    #[serde(rename = "rows")] pub rows: Vec<serde_json::Value>,
    #[serde(rename = "plan", skip_serializing_if = "Option::is_none")] pub plan: Option<serde_json::Value>,
    #[serde(rename = "nextCursor", skip_serializing_if = "Option::is_none")] pub next_cursor: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DbVectorSearchInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "database", skip_serializing_if = "Option::is_none")] pub database: Option<String>,
    #[serde(rename = "collection")] pub collection: String,
    #[serde(rename = "field")] pub field: String,
    #[serde(rename = "vector")] pub vector: Vec<f64>,
    #[serde(rename = "where", skip_serializing_if = "Option::is_none")] pub r#where: Option<serde_json::Value>,
    #[serde(rename = "limit", skip_serializing_if = "Option::is_none")] pub limit: Option<i64>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DbVectorSearchOutputItemsItem {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "score")] pub score: f64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DbVectorSearchOutput {
    #[serde(rename = "items")] pub items: Vec<DbVectorSearchOutputItemsItem>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DbUpdateInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "database", skip_serializing_if = "Option::is_none")] pub database: Option<String>,
    #[serde(rename = "collection")] pub collection: String,
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "data")] pub data: serde_json::Value,
    #[serde(rename = "replace", skip_serializing_if = "Option::is_none")] pub replace: Option<bool>,
    #[serde(rename = "expectedUpdatedAt", skip_serializing_if = "Option::is_none")] pub expected_updated_at: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DbUpdateOutput {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "createdAt")] pub created_at: String,
    #[serde(rename = "updatedAt")] pub updated_at: String,
    #[serde(rename = "data")] pub data: serde_json::Value,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DbUpsertInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "database", skip_serializing_if = "Option::is_none")] pub database: Option<String>,
    #[serde(rename = "collection")] pub collection: String,
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "data")] pub data: serde_json::Value,
    #[serde(rename = "expectedUpdatedAt", skip_serializing_if = "Option::is_none")] pub expected_updated_at: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DbUpsertOutput {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "createdAt")] pub created_at: String,
    #[serde(rename = "updatedAt")] pub updated_at: String,
    #[serde(rename = "data")] pub data: serde_json::Value,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DbDeleteInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "database", skip_serializing_if = "Option::is_none")] pub database: Option<String>,
    #[serde(rename = "collection")] pub collection: String,
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "expectedUpdatedAt", skip_serializing_if = "Option::is_none")] pub expected_updated_at: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DbDeleteOutput {
    #[serde(rename = "deleted")] pub deleted: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DbBulkInsertInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "database", skip_serializing_if = "Option::is_none")] pub database: Option<String>,
    #[serde(rename = "collection")] pub collection: String,
    #[serde(rename = "items")] pub items: Vec<serde_json::Value>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DbBulkInsertOutput {
    #[serde(rename = "count")] pub count: i64,
    #[serde(rename = "ids")] pub ids: Vec<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DbBulkUpdateInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "database", skip_serializing_if = "Option::is_none")] pub database: Option<String>,
    #[serde(rename = "collection")] pub collection: String,
    #[serde(rename = "where")] pub r#where: serde_json::Value,
    #[serde(rename = "data")] pub data: serde_json::Value,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DbBulkUpdateOutput {
    #[serde(rename = "count")] pub count: i64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DbBulkDeleteInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "database", skip_serializing_if = "Option::is_none")] pub database: Option<String>,
    #[serde(rename = "collection")] pub collection: String,
    #[serde(rename = "where")] pub r#where: serde_json::Value,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DbBulkDeleteOutput {
    #[serde(rename = "count")] pub count: i64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DbTransactionInputOperationsItem {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "collection")] pub collection: String,
    #[serde(rename = "id", skip_serializing_if = "Option::is_none")] pub id: Option<String>,
    #[serde(rename = "data", skip_serializing_if = "Option::is_none")] pub data: Option<serde_json::Value>,
    #[serde(rename = "expectedUpdatedAt", skip_serializing_if = "Option::is_none")] pub expected_updated_at: Option<String>,
    #[serde(rename = "ifUpdatedAt", skip_serializing_if = "Option::is_none")] pub if_updated_at: Option<String>,
    #[serde(rename = "ifExists", skip_serializing_if = "Option::is_none")] pub if_exists: Option<bool>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DbTransactionInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "database", skip_serializing_if = "Option::is_none")] pub database: Option<String>,
    #[serde(rename = "operations")] pub operations: Vec<DbTransactionInputOperationsItem>,
    #[serde(rename = "returnDocuments", skip_serializing_if = "Option::is_none")] pub return_documents: Option<bool>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DbTransactionOutputResultsItemDocumentValue {
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "createdAt")] pub created_at: String,
    #[serde(rename = "updatedAt")] pub updated_at: String,
    #[serde(rename = "data")] pub data: serde_json::Value,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DbTransactionOutputResultsItem {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "collection")] pub collection: String,
    #[serde(rename = "id")] pub id: String,
    #[serde(rename = "missing", skip_serializing_if = "Option::is_none")] pub missing: Option<bool>,
    #[serde(rename = "updatedAt", skip_serializing_if = "Option::is_none")] pub updated_at: Option<String>,
    #[serde(rename = "document", skip_serializing_if = "Option::is_none")] pub document: Option<DbTransactionOutputResultsItemDocumentValue>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DbTransactionOutput {
    #[serde(rename = "results")] pub results: Vec<DbTransactionOutputResultsItem>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DbTenantInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "database", skip_serializing_if = "Option::is_none")] pub database: Option<String>,
    #[serde(rename = "externalId", skip_serializing_if = "Option::is_none")] pub external_id: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DbTenantOutput {
    #[serde(rename = "tenantId")] pub tenant_id: String,
    #[serde(rename = "externalId")] pub external_id: String,
    #[serde(rename = "database")] pub database: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct FilesPutInput {
    #[serde(rename = "op")] pub op: String,
    #[serde(rename = "bucket")] pub bucket: String,
    #[serde(rename = "key")] pub key: String,
    #[serde(rename = "contentType", skip_serializing_if = "Option::is_none")] pub content_type: Option<String>,
    #[serde(rename = "ifNoneMatch", skip_serializing_if = "Option::is_none")] pub if_none_match: Option<serde_json::Value>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct FilesPutOutput {
    #[serde(rename = "key")] pub key: String,
    #[serde(rename = "sizeBytes")] pub size_bytes: i64,
    #[serde(rename = "sha256")] pub sha256: String,
    #[serde(rename = "contentType")] pub content_type: String,
    #[serde(rename = "etag")] pub etag: String,
    #[serde(rename = "updatedAt")] pub updated_at: String,
}
