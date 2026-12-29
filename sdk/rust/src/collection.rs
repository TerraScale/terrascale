use serde::de::DeserializeOwned;
use serde::Serialize;
use serde_json::{json, Value};
use std::fmt;
use std::marker::PhantomData;
use std::sync::Arc;

use crate::canonical_query::{canonical_count_params, canonical_query_params, canonical_search_params};
use crate::database::Database;
use crate::error::{SdkError, SdkResult, DOCUMENT_NOT_FOUND};
use crate::filter::{write_filter_node, Filter, FilterNode};
use crate::models::{
    AggregateAnswer, AggregateBody, AggregateOptions, AggregateRequest, AggregateResponse, BulkInsertResponse,
    BulkWriteResponse, CollectionDefinition, DeletedResponse, IncludeSpec, IndexInfo, ItemsEnvelope, QueryRequest,
    QueryResponse, SearchHits, SearchLanguage, SearchMatch, SearchRequest, SearchVector, SortSpec, StoredDocument,
};
use crate::path::{encode_component_into, validate_segment};
use crate::query::{write_query_request, QueryBuilder};
use crate::realtime::{ChangeSubscription, SubscribeOptions};
use crate::schema::{CollectionSchema, FieldSpec, RelationSpec};
use crate::transport::{Call, RequestOptions, Transport};
use crate::unset::{encode_object, encode_patch};
use crate::vector_search::{VectorSearchOptions, VectorSearchRequest, VectorSearchResponse};

pub const MAX_BULK_INSERT_DOCUMENTS: usize = 10_000;

fn document_name(value: &str) -> bool {
    (1..=128).contains(&value.len()) && value.bytes().all(|b| b.is_ascii_alphanumeric() || matches!(b, b'_' | b'-'))
}

#[derive(Debug, Clone, Default)]
pub struct GetOptions {
    pub include: Vec<String>,
    pub select: Vec<String>,
    pub request: RequestOptions,
}

#[derive(Debug, Clone, Default)]
pub struct ListOptions {
    pub limit: Option<u32>,
    pub offset: Option<u32>,
    pub cursor: Option<String>,
    pub include_total: Option<bool>,
    pub sort: Vec<SortSpec>,
    pub include: Vec<String>,
    pub select: Vec<String>,
    pub filter: Option<FilterNode>,
    pub request: RequestOptions,
}

#[derive(Debug, Clone, Default)]
pub struct SearchOptions {
    pub limit: Option<u32>,
    pub offset: Option<u32>,
    pub filter: Option<FilterNode>,
    pub include: Vec<IncludeSpec>,
    pub select: Vec<String>,
    pub include_total: Option<bool>,
    pub matching: Option<SearchMatch>,
    pub languages: Vec<SearchLanguage>,
    pub scores: bool,
    pub vector: Option<SearchVector>,
    pub request: RequestOptions,
}

#[derive(Debug, Clone, Default)]
pub struct WriteOptions {
    pub expected_updated_at: Option<String>,
    pub request: RequestOptions,
}

#[derive(Debug, Clone, Default)]
pub struct UpdateOptions {
    pub unset: Vec<String>,
    pub expected_updated_at: Option<String>,
    pub request: RequestOptions,
}

pub(crate) fn joined(values: &[String]) -> Option<String> {
    if values.is_empty() {
        None
    } else {
        Some(values.join(","))
    }
}

fn count_of(count: Option<&Value>) -> SdkResult<u64> {
    count
        .and_then(Value::as_u64)
        .or_else(|| count.and_then(Value::as_f64).filter(|v| v.is_finite() && *v >= 0.0).map(|v| v as u64))
        .ok_or_else(|| SdkError::parse_error("Expected a numeric count in the count response."))
}

impl ListOptions {
    fn to_query(&self) -> QueryRequest {
        QueryRequest {
            filter: self.filter.clone(),
            sort: self.sort.clone(),
            include: self.include.iter().map(IncludeSpec::new).collect(),
            select: Some(self.select.clone()).filter(|select| !select.is_empty()),
            limit: self.limit,
            offset: self.offset,
            cursor: non_empty(self.cursor.as_ref()),
            include_total: self.include_total,
        }
    }
}

pub(crate) fn filter_json(filter: Option<&FilterNode>) -> SdkResult<Option<String>> {
    match filter {
        None => Ok(None),
        Some(node) => serde_json::to_string(node)
            .map(Some)
            .map_err(|e| SdkError::invalid_request(format!("Failed to serialize filter: {e}"))),
    }
}

fn non_empty(value: Option<&String>) -> Option<String> {
    value.filter(|v| !v.is_empty()).cloned()
}

fn expected_version(value: Option<&str>) -> SdkResult<Option<String>> {
    if value.is_some_and(|v| v.trim().is_empty()) {
        return Err(SdkError::validation_error("expected_updated_at must not be blank."));
    }
    Ok(value.map(str::to_owned))
}

fn encode_db_prefix(project_id: Option<&str>, database: &str) -> SdkResult<String> {
    let project = project_id.filter(|p| !p.is_empty());
    let capacity = project.map_or(0, |p| p.len() + 10) + database.len() + 11;
    let mut out = String::with_capacity(capacity);
    if let Some(project) = project {
        validate_segment(project)?;
        out.push_str("/projects/");
        encode_component_into(&mut out, project);
    }
    validate_segment(database)?;
    out.push_str("/databases/");
    encode_component_into(&mut out, database);
    Ok(out)
}

fn encode_col_prefix(db_prefix: &SdkResult<String>, name: &str) -> SdkResult<String> {
    let base = db_prefix.as_ref().map_err(Clone::clone)?;
    validate_segment(name)?;
    let mut out = String::with_capacity(base.len() + name.len() + 13);
    out.push_str(base);
    out.push_str("/collections/");
    encode_component_into(&mut out, name);
    Ok(out)
}

fn append_segments(prefix: &SdkResult<String>, rest: &[&str]) -> SdkResult<String> {
    let base = prefix.as_ref().map_err(Clone::clone)?;
    let extra: usize = rest.iter().map(|s| s.len() + 1).sum();
    let mut out = String::with_capacity(base.len() + extra);
    out.push_str(base);
    for segment in rest {
        validate_segment(segment)?;
        out.push('/');
        encode_component_into(&mut out, segment);
    }
    Ok(out)
}

#[inline]
fn is_plain_unreserved(segment: &str) -> bool {
    let bytes = segment.as_bytes();
    if bytes.is_empty() || segment == "." || segment == ".." {
        return false;
    }
    bytes
        .iter()
        .all(|&b| b.is_ascii_alphanumeric() || matches!(b, b'-' | b'_' | b'.' | b'!' | b'~' | b'*' | b'\'' | b'(' | b')'))
}

fn append_static(prefix: &SdkResult<String>, suffix: &str) -> SdkResult<String> {
    let base = prefix.as_ref().map_err(Clone::clone)?;
    let mut out = String::with_capacity(base.len() + suffix.len());
    out.push_str(base);
    out.push_str(suffix);
    Ok(out)
}

fn clone_path(path: &SdkResult<String>) -> SdkResult<String> {
    path.clone()
}

fn doc_path_from(prefix: &SdkResult<String>, id: &str) -> SdkResult<String> {
    let base = prefix.as_ref().map_err(Clone::clone)?;
    if is_plain_unreserved(id) {
        let mut out = String::with_capacity(base.len() + id.len());
        out.push_str(base);
        out.push_str(id);
        return Ok(out);
    }
    validate_segment(id)?;
    let mut out = String::with_capacity(base.len() + id.len() + 8);
    out.push_str(base);
    encode_component_into(&mut out, id);
    Ok(out)
}

pub(crate) struct CollectionCtx {
    pub transport: Transport,
    pub project_id: Option<String>,
    pub database: String,
    pub name: String,
    db_prefix: SdkResult<String>,
    col_prefix: SdkResult<String>,
    docs_path: SdkResult<String>,
    docs_prefix: SdkResult<String>,
    query_path: SdkResult<String>,
    search_path: SdkResult<String>,
    count_path: SdkResult<String>,
    bulk_insert_path: SdkResult<String>,
    bulk_update_path: SdkResult<String>,
    bulk_delete_path: SdkResult<String>,
    aggregate_path: SdkResult<String>,
    vector_search_path: SdkResult<String>,
}

pub struct Collection<T = Value> {
    ctx: Arc<CollectionCtx>,
    _marker: PhantomData<fn() -> T>,
}

impl<T> Clone for Collection<T> {
    fn clone(&self) -> Self {
        Self { ctx: self.ctx.clone(), _marker: PhantomData }
    }
}

impl<T> fmt::Debug for Collection<T> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("Collection")
            .field("project_id", &self.ctx.project_id)
            .field("database", &self.ctx.database)
            .field("name", &self.ctx.name)
            .finish()
    }
}

impl<T> Collection<T> {
    pub(crate) fn new(transport: Transport, project_id: Option<String>, database: String, name: String) -> Self {
        let db_prefix = encode_db_prefix(project_id.as_deref(), &database);
        let col_prefix = encode_col_prefix(&db_prefix, &name);
        let docs_path = append_static(&col_prefix, "/documents");
        let docs_prefix = append_static(&col_prefix, "/documents/");
        let query_path = append_static(&col_prefix, "/query");
        let search_path = append_static(&col_prefix, "/search");
        let count_path = append_static(&col_prefix, "/count");
        let bulk_insert_path = append_static(&col_prefix, "/bulk/insert");
        let bulk_update_path = append_static(&col_prefix, "/bulk/update");
        let bulk_delete_path = append_static(&col_prefix, "/bulk/delete");
        let aggregate_path = append_static(&col_prefix, "/aggregate");
        let vector_search_path = append_static(&col_prefix, "/vector-search");
        Self {
            ctx: Arc::new(CollectionCtx {
                transport,
                project_id,
                database,
                name,
                db_prefix,
                col_prefix,
                docs_path,
                docs_prefix,
                query_path,
                search_path,
                count_path,
                bulk_insert_path,
                bulk_update_path,
                bulk_delete_path,
                aggregate_path,
                vector_search_path,
            }),
            _marker: PhantomData,
        }
    }

    pub fn name(&self) -> &str {
        &self.ctx.name
    }

    pub fn database(&self) -> &str {
        &self.ctx.database
    }

    pub fn project_id(&self) -> Option<&str> {
        self.ctx.project_id.as_deref()
    }

    pub(crate) fn transport(&self) -> &Transport {
        &self.ctx.transport
    }

    pub(crate) fn live_database(&self) -> Database {
        Database::new(self.ctx.transport.clone(), self.ctx.project_id.clone(), self.ctx.database.clone())
    }

    pub fn typed<U>(&self) -> Collection<U> {
        Collection { ctx: self.ctx.clone(), _marker: PhantomData }
    }


    fn database_path(&self, rest: &[&str]) -> SdkResult<String> {
        append_segments(&self.ctx.db_prefix, rest)
    }

    pub(crate) fn path(&self, rest: &[&str]) -> SdkResult<String> {
        append_segments(&self.ctx.col_prefix, rest)
    }

    pub fn query(&self) -> QueryBuilder<T> {
        QueryBuilder::bound(self.clone())
    }

    pub fn subscribe(&self, options: SubscribeOptions) -> SdkResult<ChangeSubscription<T>>
    where
        T: DeserializeOwned,
    {
        ChangeSubscription::new(self.ctx.transport.clone(), self.path(&["events"])?, options, true)
    }

    pub async fn create(&self, schema: Option<&CollectionSchema>, options: Option<&RequestOptions>) -> SdkResult<CollectionDefinition> {
        let request = match schema {
            Some(schema) => schema.to_create_request(),
            None => CollectionSchema::schemaless(&self.ctx.name).to_create_request(),
        };
        let call = Call::post(self.database_path(&["collections"])?, options).json(&request)?;
        self.ctx.transport.json(call).await
    }

    pub async fn describe(&self, options: Option<&RequestOptions>) -> SdkResult<CollectionDefinition> {
        self.ctx.transport.json(Call::get(self.path(&[])?, options)).await
    }

    pub async fn drop(&self, options: Option<&RequestOptions>) -> SdkResult<DeletedResponse> {
        self.ctx.transport.json(Call::delete(self.path(&[])?, options)).await
    }

    pub async fn add_field(&self, name: &str, spec: &FieldSpec, options: Option<&RequestOptions>) -> SdkResult<CollectionDefinition> {
        let body = json!({ "field": spec.to_definition(name) });
        self.ctx.transport.json(Call::post(self.path(&["fields"])?, options).json(&body)?).await
    }

    pub async fn drop_field(&self, field: &str, options: Option<&RequestOptions>) -> SdkResult<CollectionDefinition> {
        self.ctx.transport.json(Call::delete(self.path(&["fields", field])?, options)).await
    }

    pub async fn add_relation(&self, name: &str, spec: &RelationSpec, options: Option<&RequestOptions>) -> SdkResult<CollectionDefinition> {
        let body = json!({ "relation": spec.to_definition(name) });
        self.ctx.transport.json(Call::post(self.path(&["relations"])?, options).json(&body)?).await
    }

    pub async fn drop_relation(&self, relation: &str, options: Option<&RequestOptions>) -> SdkResult<CollectionDefinition> {
        self.ctx.transport.json(Call::delete(self.path(&["relations", relation])?, options)).await
    }

    pub async fn create_index(&self, name: &str, fields: &[&str], unique: bool, options: Option<&RequestOptions>) -> SdkResult<CollectionDefinition> {
        let body = json!({ "name": name, "fields": fields, "unique": unique });
        self.ctx.transport.json(Call::post(self.path(&["indexes"])?, options).json(&body)?).await
    }

    pub async fn list_indexes(&self, options: Option<&RequestOptions>) -> SdkResult<Vec<IndexInfo>> {
        let envelope: ItemsEnvelope<IndexInfo> = self.ctx.transport.json(Call::get(self.path(&["indexes"])?, options)).await?;
        Ok(envelope.items)
    }

    pub async fn drop_index(&self, name: &str, options: Option<&RequestOptions>) -> SdkResult<DeletedResponse> {
        self.ctx.transport.json(Call::delete(self.path(&["indexes", name])?, options)).await
    }

    pub async fn count(&self, filter: Option<&FilterNode>, options: Option<&RequestOptions>) -> SdkResult<u64> {
        if let Some(params) = canonical_count_params(filter)? {
            let call = Call::get(clone_path(&self.ctx.count_path)?, options)
                .queries(params)
                .edge_read(self.ctx.project_id.as_deref());
            let body: Value = self.ctx.transport.json(call).await?;
            return count_of(body.get("count"));
        }
        let request = QueryRequest { filter: filter.cloned(), limit: Some(1), include_total: Some(true), ..QueryRequest::default() };
        let mut encoded = Vec::with_capacity(128);
        write_query_request(&mut encoded, &request)?;
        let call = Call::post(clone_path(&self.ctx.query_path)?, options).idempotent(true).json_bytes(encoded);
        let body: Value = self.ctx.transport.json(call).await?;
        count_of(body.get("total"))
    }

    pub async fn bulk_update<P: Serialize + ?Sized>(&self, filter: &FilterNode, set: &P, options: Option<&RequestOptions>) -> SdkResult<BulkWriteResponse> {
        let mut body = Vec::with_capacity(192);
        body.extend_from_slice(b"{\"where\":");
        write_filter_node(&mut body, filter)?;
        body.extend_from_slice(b",\"set\":");
        let start = body.len();
        serde_json::to_writer(&mut body, set)
            .map_err(|e| SdkError::invalid_document(format!("Bulk update patch could not be serialized: {e}")))?;
        if body.get(start) != Some(&b'{') {
            return Err(SdkError::invalid_document("Bulk update patch must be a JSON object."));
        }
        body.push(b'}');
        self.ctx.transport.json(Call::post(clone_path(&self.ctx.bulk_update_path)?, options).json_bytes(body)).await
    }

    pub async fn bulk_delete(&self, filter: &FilterNode, options: Option<&RequestOptions>) -> SdkResult<BulkWriteResponse> {
        let mut body = Vec::with_capacity(128);
        body.extend_from_slice(b"{\"where\":");
        write_filter_node(&mut body, filter)?;
        body.push(b'}');
        self.ctx.transport.json(Call::post(clone_path(&self.ctx.bulk_delete_path)?, options).json_bytes(body)).await
    }

    pub async fn delete(&self, id: &str, options: Option<&WriteOptions>) -> SdkResult<DeletedResponse> {
        let expected = expected_version(options.and_then(|o| o.expected_updated_at.as_deref()))?;
        let call = Call::delete(doc_path_from(&self.ctx.docs_prefix, id)?, options.map(|o| &o.request))
            .idempotent(expected.is_none())
            .query("expectedUpdatedAt", expected);
        self.ctx.transport.json(call).await
    }

    pub async fn aggregate(&self, request: &AggregateRequest, options: Option<&RequestOptions>) -> SdkResult<AggregateResponse> {
        self.ctx.transport.json(Call::post(clone_path(&self.ctx.aggregate_path)?, options).idempotent(true).json(request)?).await
    }

    pub async fn aggregate_with(
        &self,
        request: &AggregateRequest,
        aggregate: &AggregateOptions,
        options: Option<&RequestOptions>,
    ) -> SdkResult<AggregateAnswer> {
        let body = AggregateBody { request, options: aggregate };
        let answer = self.ctx.transport.json(Call::post(clone_path(&self.ctx.aggregate_path)?, options).idempotent(true).json(&body)?).await?;
        aggregate.check(answer)
    }

    pub async fn vector_search(&self, field: &str, vector: &[f64], options: Option<&VectorSearchOptions>) -> SdkResult<VectorSearchResponse> {
        let request = VectorSearchRequest::build(field, vector, options)?;
        let call = Call::post(clone_path(&self.ctx.vector_search_path)?, options.map(|o| &o.request)).idempotent(true).json(&request)?;
        self.ctx.transport.json(call).await
    }
}

impl<T> Collection<T>
where
    T: DeserializeOwned,
{
    pub async fn insert<D: Serialize + ?Sized>(&self, data: &D, options: Option<&RequestOptions>) -> SdkResult<StoredDocument<T>> {
        let body = encode_object(data, "Document")?;
        self.ctx.transport.json(Call::post(clone_path(&self.ctx.docs_path)?, options).json_bytes(body)).await
    }

    pub async fn get(&self, id: &str, options: Option<&GetOptions>) -> SdkResult<StoredDocument<T>> {
        let call = Call::get(doc_path_from(&self.ctx.docs_prefix, id)?, options.map(|o| &o.request))
            .query("include", options.and_then(|o| joined(&o.include)))
            .query("select", options.and_then(|o| joined(&o.select)))
            .edge_read(self.ctx.project_id.as_deref());
        self.ctx.transport.json(call).await
    }

    pub async fn get_many(&self, ids: &[impl AsRef<str>], options: Option<&GetOptions>) -> SdkResult<Vec<Option<StoredDocument<T>>>>
    where
        T: Clone,
    {
        if ids.len() > 500 || ids.iter().any(|id| id.as_ref().is_empty()) {
            return Err(SdkError::validation_error("get_many accepts up to 500 non-empty document IDs."));
        }
        if ids.is_empty() {
            return Ok(Vec::new());
        }
        let mut keys: Vec<&str> = ids.iter().map(AsRef::as_ref).collect();
        keys.sort_unstable();
        keys.dedup();
        if let [id] = keys.as_slice() {
            let simple = options.is_none_or(|o| {
                o.include.is_empty() && o.select.len() <= 8 && o.select.iter().all(|field| document_name(field))
            });
            if simple && document_name(id) {
                let document = match self.get(id, options).await {
                    Ok(document) => Some(document),
                    Err(error) if error.status == Some(404) && error.code == DOCUMENT_NOT_FOUND => None,
                    Err(error) => return Err(error),
                };
                return Ok(vec![document; ids.len()]);
            }
        }
        let request = QueryRequest {
            limit: Some(keys.len() as u32),
            include_total: Some(false),
            filter: Some(Filter::in_list("id", keys)),
            include: options.map(|o| o.include.iter().map(IncludeSpec::new).collect()).unwrap_or_default(),
            select: options.filter(|o| !o.select.is_empty()).map(|o| o.select.clone()),
            ..QueryRequest::default()
        };
        let page = self.run_query(&request, options.map(|o| &o.request)).await?;
        let by_id: std::collections::HashMap<_, _> = page.items.iter().map(|row| (row.id.as_str(), row)).collect();
        Ok(ids.iter().map(|id| by_id.get(id.as_ref()).copied().cloned()).collect())
    }

    pub async fn list(&self, options: Option<&ListOptions>) -> SdkResult<QueryResponse<T>> {
        let request = options.map(ListOptions::to_query).unwrap_or_default();
        self.run_query(&request, options.map(|o| &o.request)).await
    }

    pub async fn update<P: Serialize + ?Sized>(&self, id: &str, patch: &P, options: Option<&UpdateOptions>) -> SdkResult<StoredDocument<T>> {
        let unset = options.map(|o| o.unset.as_slice()).unwrap_or(&[]);
        let body = encode_patch(patch, unset, "Update patch")?;
        let call = Call::new(reqwest::Method::PATCH, doc_path_from(&self.ctx.docs_prefix, id)?, options.map(|o| &o.request))
            .query("expectedUpdatedAt", expected_version(options.and_then(|o| o.expected_updated_at.as_deref()))?)
            .json_bytes(body);
        self.ctx.transport.json(call).await
    }

    pub async fn upsert<D: Serialize + ?Sized>(&self, id: &str, data: &D, options: Option<&WriteOptions>) -> SdkResult<StoredDocument<T>> {
        let body = encode_object(data, "Document")?;
        let expected = expected_version(options.and_then(|o| o.expected_updated_at.as_deref()))?;
        let call = Call::new(reqwest::Method::PUT, doc_path_from(&self.ctx.docs_prefix, id)?, options.map(|o| &o.request))
            .idempotent(expected.is_none())
            .query("expectedUpdatedAt", expected)
            .json_bytes(body);
        self.ctx.transport.json(call).await
    }

    pub async fn bulk_insert<D: Serialize>(&self, documents: &[D], options: Option<&RequestOptions>) -> SdkResult<BulkInsertResponse<T>> {
        if documents.is_empty() {
            return Err(SdkError::validation_error(format!("documents must contain between 1 and {MAX_BULK_INSERT_DOCUMENTS} documents.")));
        }
        if documents.len() > MAX_BULK_INSERT_DOCUMENTS {
            return Err(SdkError::validation_error(format!(
                "bulk_insert accepts at most {MAX_BULK_INSERT_DOCUMENTS} documents per call; got {}. Nothing was sent. Insert in chunks of at most {MAX_BULK_INSERT_DOCUMENTS} and handle each chunk's result.",
                documents.len()
            )));
        }
        let mut body = Vec::with_capacity(documents.len() * 96 + 16);
        body.extend_from_slice(b"{\"documents\":[");
        for (index, document) in documents.iter().enumerate() {
            if index > 0 {
                body.push(b',');
            }
            let start = body.len();
            serde_json::to_writer(&mut body, document)
                .map_err(|e| SdkError::invalid_document(format!("Each bulk insert document could not be serialized: {e}")))?;
            if body.get(start) != Some(&b'{') {
                return Err(SdkError::invalid_document("Each bulk insert document must be a JSON object."));
            }
        }
        body.extend_from_slice(b"]}");
        self.ctx.transport.json(Call::post(clone_path(&self.ctx.bulk_insert_path)?, options).json_bytes(body)).await
    }

    pub async fn run_query(&self, request: &QueryRequest, options: Option<&RequestOptions>) -> SdkResult<QueryResponse<T>> {
        if let Some(params) = canonical_query_params(request)? {
            let call = Call::get(clone_path(&self.ctx.docs_path)?, options)
                .queries(params)
                .edge_read(self.ctx.project_id.as_deref());
            return self.ctx.transport.json(call).await;
        }
        let mut encoded = Vec::with_capacity(256);
        write_query_request(&mut encoded, request)?;
        self.post_query(encoded, options).await
    }

    pub(crate) async fn post_query(&self, body: Vec<u8>, options: Option<&RequestOptions>) -> SdkResult<QueryResponse<T>> {
        self.ctx.transport.json(Call::post(clone_path(&self.ctx.query_path)?, options).idempotent(true).json_bytes(body)).await
    }

    pub async fn search(&self, query: &str, options: Option<&SearchOptions>) -> SdkResult<QueryResponse<T>> {
        self.run_search(query, options, false).await
    }

    pub async fn search_ids(&self, query: &str, options: Option<&SearchOptions>) -> SdkResult<SearchHits> {
        if options.is_some_and(|o| !o.select.is_empty() || !o.include.is_empty()) {
            return Err(SdkError::validation_error("search_ids returns ids and scores only, so select and include cannot be set."));
        }
        self.run_search(query, options, true).await
    }

    async fn run_search<R: DeserializeOwned>(&self, query: &str, options: Option<&SearchOptions>, ids_only: bool) -> SdkResult<R> {
        let path = clone_path(&self.ctx.search_path)?;
        if let Some(params) = canonical_search_params(query, options, ids_only)? {
            let call = Call::get(path, options.map(|o| &o.request))
                .queries(params)
                .edge_read(self.ctx.project_id.as_deref());
            return self.ctx.transport.json(call).await;
        }
        let request = SearchRequest {
            query: query.to_owned(),
            limit: options.and_then(|o| o.limit),
            offset: options.and_then(|o| o.offset),
            filter: options.and_then(|o| o.filter.clone()),
            include: options.map(|o| o.include.clone()).filter(|v| !v.is_empty()),
            select: options.map(|o| o.select.clone()).filter(|v| !v.is_empty()),
            include_total: options.and_then(|o| o.include_total),
            matching: options.and_then(|o| o.matching),
            languages: options.map(|o| o.languages.clone()).unwrap_or_default(),
            scores: options.is_some_and(|o| o.scores),
            ids_only,
            vector: options.and_then(|o| o.vector.clone()),
        };
        let call = Call::post(path, options.map(|o| &o.request)).idempotent(true).json(&request)?;
        self.ctx.transport.json(call).await
    }
}
