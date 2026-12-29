use futures_core::Stream;
use futures_util::StreamExt;
use serde::de::DeserializeOwned;
use serde_json::Value;
use std::time::Duration;

use crate::collection::Collection;
use crate::enums::{FilterOp, SortDirection};
use crate::error::{SdkError, SdkResult};
use crate::expr::Expr;
use crate::filter::{combine, write_filter_node, write_json_str, write_u32, FieldName, Filter, FilterNode};
use crate::live::{LiveQuery, LiveSessionOptions};
use crate::models::{IncludeSpec, QueryRequest, QueryResponse, SortSpec, StoredDocument};
use crate::pagination::stream_cursor_pages;
use crate::query_expr::{QueryExpressions, SelectEntry, SortEntry};
use crate::transport::RequestOptions;

#[inline]
fn write_sort_direction(out: &mut Vec<u8>, direction: SortDirection) {
    match direction {
        SortDirection::Asc => out.extend_from_slice(b"\"Asc\""),
        SortDirection::Desc => out.extend_from_slice(b"\"Desc\""),
    }
}

pub(crate) fn write_query_request(out: &mut Vec<u8>, request: &QueryRequest) -> SdkResult<()> {
    out.push(b'{');
    let mut first = true;
    if let Some(filter) = request.filter.as_ref() {
        out.extend_from_slice(b"\"where\":");
        write_filter_node(out, filter)?;
        first = false;
    }
    if !request.sort.is_empty() {
        if !first {
            out.push(b',');
        }
        first = false;
        out.extend_from_slice(b"\"sort\":[");
        for (i, spec) in request.sort.iter().enumerate() {
            if i > 0 {
                out.push(b',');
            }
            out.extend_from_slice(b"{\"field\":");
            write_json_str(out, spec.field.as_ref());
            if let Some(dir) = spec.direction {
                out.extend_from_slice(b",\"direction\":");
                write_sort_direction(out, dir);
            }
            out.push(b'}');
        }
        out.push(b']');
    }
    if !request.include.is_empty() {
        if !first {
            out.push(b',');
        }
        first = false;
        out.extend_from_slice(b"\"include\":");
        serde_json::to_writer(&mut *out, &request.include)
            .map_err(|e| SdkError::invalid_request(format!("Failed to serialize request body: {e}")))?;
    }
    if let Some(select) = request.select.as_deref() {
        if !first {
            out.push(b',');
        }
        first = false;
        out.extend_from_slice(b"\"select\":[");
        for (i, field) in select.iter().enumerate() {
            if i > 0 {
                out.push(b',');
            }
            write_json_str(out, field);
        }
        out.push(b']');
    }
    if let Some(limit) = request.limit {
        out.extend_from_slice(if first { b"\"limit\":" } else { b",\"limit\":" });
        first = false;
        write_u32(out, limit);
    }
    if let Some(offset) = request.offset {
        out.extend_from_slice(if first { b"\"offset\":" } else { b",\"offset\":" });
        first = false;
        write_u32(out, offset);
    }
    if let Some(cursor) = request.cursor.as_deref() {
        out.extend_from_slice(if first { b"\"cursor\":" } else { b",\"cursor\":" });
        first = false;
        write_json_str(out, cursor);
    }
    if let Some(include_total) = request.include_total {
        if !first {
            out.push(b',');
        }
        out.extend_from_slice(if include_total { b"\"includeTotal\":true" } else { b"\"includeTotal\":false" });
    }
    out.push(b'}');
    Ok(())
}

#[derive(Debug)]
pub struct QueryBuilder<T> {
    collection: Option<Collection<T>>,
    request: QueryRequest,
    expressions: QueryExpressions,
}

impl<T> Clone for QueryBuilder<T> {
    fn clone(&self) -> Self {
        Self { collection: self.collection.clone(), request: self.request.clone(), expressions: self.expressions.clone() }
    }
}

impl<T> QueryBuilder<T> {
    pub fn detached() -> Self {
        Self { collection: None, request: QueryRequest::default(), expressions: QueryExpressions::default() }
    }

    pub(crate) fn bound(collection: Collection<T>) -> Self {
        Self { collection: Some(collection), request: QueryRequest::default(), expressions: QueryExpressions::default() }
    }

    pub fn request(&self) -> &QueryRequest {
        &self.request
    }

    pub fn into_request(self) -> QueryRequest {
        self.request
    }

    pub fn try_into_request(self) -> SdkResult<QueryRequest> {
        if self.has_expressions() {
            return Err(SdkError::validation_error(
                "This query has computed select entries or an expression sort, which a QueryRequest cannot hold; run it with run() or send encode_body().",
            ));
        }
        Ok(self.request)
    }

    pub fn has_expressions(&self) -> bool {
        !self.expressions.is_empty()
    }

    pub fn encode_body(&self) -> SdkResult<Vec<u8>> {
        if self.has_expressions() {
            return self.expressions.encode(&self.request);
        }
        let mut out = Vec::with_capacity(256);
        write_query_request(&mut out, &self.request)?;
        Ok(out)
    }

    pub fn filter(mut self, node: FilterNode) -> Self {
        self.request.filter = Some(combine(FilterOp::And, self.request.filter.take(), node));
        self
    }

    pub fn and(self, node: FilterNode) -> Self {
        self.filter(node)
    }

    pub fn or(mut self, node: FilterNode) -> Self {
        self.request.filter = Some(combine(FilterOp::Or, self.request.filter.take(), node));
        self
    }

    pub fn not(self, node: FilterNode) -> Self {
        self.filter(Filter::not(node))
    }

    pub fn where_relation(self, relation: impl Into<String>, filter: Option<FilterNode>) -> Self {
        self.filter(Filter::relation(relation, filter))
    }

    pub fn where_eq(self, field: impl Into<FieldName>, value: impl Into<Value>) -> Self {
        self.filter(Filter::eq(field, value))
    }

    pub fn where_neq(self, field: impl Into<FieldName>, value: impl Into<Value>) -> Self {
        self.filter(Filter::neq(field, value))
    }

    pub fn where_gt(self, field: impl Into<FieldName>, value: impl Into<Value>) -> Self {
        self.filter(Filter::gt(field, value))
    }

    pub fn where_gte(self, field: impl Into<FieldName>, value: impl Into<Value>) -> Self {
        self.filter(Filter::gte(field, value))
    }

    pub fn where_lt(self, field: impl Into<FieldName>, value: impl Into<Value>) -> Self {
        self.filter(Filter::lt(field, value))
    }

    pub fn where_lte(self, field: impl Into<FieldName>, value: impl Into<Value>) -> Self {
        self.filter(Filter::lte(field, value))
    }

    pub fn where_in<I, V>(self, field: impl Into<FieldName>, values: I) -> Self
    where
        I: IntoIterator<Item = V>,
        V: Into<Value>,
    {
        self.filter(Filter::in_list(field, values))
    }

    pub fn where_not_in<I, V>(self, field: impl Into<FieldName>, values: I) -> Self
    where
        I: IntoIterator<Item = V>,
        V: Into<Value>,
    {
        self.filter(Filter::not_in(field, values))
    }

    pub fn where_contains(self, field: impl Into<FieldName>, value: impl Into<String>) -> Self {
        self.filter(Filter::contains(field, value))
    }

    pub fn where_i_contains(self, field: impl Into<FieldName>, value: impl Into<String>) -> Self {
        self.filter(Filter::i_contains(field, value))
    }

    pub fn where_starts_with(self, field: impl Into<FieldName>, value: impl Into<String>) -> Self {
        self.filter(Filter::starts_with(field, value))
    }

    pub fn where_ends_with(self, field: impl Into<FieldName>, value: impl Into<String>) -> Self {
        self.filter(Filter::ends_with(field, value))
    }

    pub fn where_is_null(self, field: impl Into<FieldName>) -> Self {
        self.filter(Filter::is_null(field))
    }

    pub fn where_is_not_null(self, field: impl Into<FieldName>) -> Self {
        self.filter(Filter::is_not_null(field))
    }

    pub fn sort(self, field: impl Into<FieldName>, direction: SortDirection) -> Self {
        self.push_sort(SortSpec { field: field.into(), direction: Some(direction) })
    }

    pub fn sort_by(self, shorthand: &str) -> Self {
        self.push_sort(SortSpec::parse(shorthand))
    }

    fn push_sort(mut self, spec: SortSpec) -> Self {
        self.expressions.follow_sort(&spec);
        self.request.sort.push(spec);
        self
    }

    pub fn sort_expr(mut self, expr: Expr, direction: SortDirection) -> Self {
        self.expressions.push_sort(&self.request, SortEntry::expr(expr, direction));
        self
    }

    pub fn include(mut self, include: IncludeSpec) -> Self {
        self.request.include.push(include);
        self
    }

    pub fn include_relation(self, relation: impl Into<String>) -> Self {
        self.include(IncludeSpec::new(relation))
    }

    pub fn select<I, S>(mut self, fields: I) -> Self
    where
        I: IntoIterator<Item = S>,
        S: Into<String>,
    {
        self.request.select = Some(fields.into_iter().map(Into::into).collect());
        self.expressions.replace_select_fields(&self.request);
        self
    }

    pub fn select_expr(mut self, alias: impl Into<String>, expr: Expr) -> Self {
        self.expressions.push_select(&self.request, SelectEntry::computed(alias, expr));
        self
    }

    pub fn limit(mut self, limit: u32) -> Self {
        self.request.limit = Some(limit);
        self
    }

    pub fn offset(mut self, offset: u32) -> Self {
        self.request.offset = Some(offset);
        self
    }

    pub fn clear_offset(mut self) -> Self {
        self.request.offset = None;
        self
    }

    pub fn cursor(mut self, cursor: Option<&str>) -> Self {
        self.request.cursor = cursor.filter(|c| !c.is_empty()).map(str::to_owned);
        self
    }

    pub fn include_total(mut self, include_total: bool) -> Self {
        self.request.include_total = Some(include_total);
        self
    }
}

impl<T> QueryBuilder<T> {
    pub(crate) fn first_builder(&self) -> Self {
        self.clone().limit(1).include_total(false)
    }

    pub(crate) fn page_builder(&self, first: bool, cursor: Option<String>) -> Self {
        if first {
            return self.clone();
        }
        let mut next = self.clone().clear_offset();
        next.request.cursor = cursor;
        next
    }
}

impl<T> QueryBuilder<T>
where
    T: DeserializeOwned + Send + Sync + 'static,
{
    pub fn watch(&self, mut options: LiveSessionOptions) -> SdkResult<LiveQuery<T>> {
        let collection = self
            .collection
            .as_ref()
            .ok_or_else(|| SdkError::validation_error("Detached query builders describe a query and cannot be watched directly."))?;
        let database = collection.live_database();
        database.path(&["live"])?;
        options.debounce = Duration::ZERO;
        let session = database.live(options);
        let query = session.own(session.query_from::<T, T>(collection.name(), self, None));
        let error = query.get().error.clone();
        match error {
            Some(error) => {
                query.close();
                Err(error)
            }
            None => Ok(query),
        }
    }
}

impl<T> QueryBuilder<T>
where
    T: DeserializeOwned,
{
    fn executor(&self) -> SdkResult<&Collection<T>> {
        self.collection
            .as_ref()
            .ok_or_else(|| SdkError::validation_error("Detached query builders describe a query and cannot be run directly."))
    }

    pub async fn run(&self, options: Option<&RequestOptions>) -> SdkResult<QueryResponse<T>> {
        let collection = self.executor()?;
        if self.has_expressions() {
            return collection.post_query(self.encode_body()?, options).await;
        }
        collection.run_query(&self.request, options).await
    }

    pub async fn first(&self, options: Option<&RequestOptions>) -> SdkResult<Option<StoredDocument<T>>> {
        let single = self.first_builder();
        let page = single.run(options).await?;
        Ok(page.items.into_iter().next())
    }
}

impl<T> QueryBuilder<T>
where
    T: DeserializeOwned + Send + 'static,
{
    pub fn stream_pages(&self, options: Option<RequestOptions>) -> impl Stream<Item = SdkResult<QueryResponse<T>>> + Send + 'static {
        let base = self.clone();
        let initial = base.request.cursor.clone();
        let mut first = true;
        stream_cursor_pages(
            move |cursor: Option<String>| {
                let builder = base.page_builder(first, cursor);
                first = false;
                let options = options.clone();
                async move { builder.run(options.as_ref()).await }
            },
            initial,
        )
    }

    pub fn stream_items(&self, options: Option<RequestOptions>) -> impl Stream<Item = SdkResult<StoredDocument<T>>> + Send + 'static {
        self.stream_pages(options)
            .scan(false, |failed, page| {
                if *failed {
                    return futures_util::future::ready(None);
                }
                let items: Vec<SdkResult<StoredDocument<T>>> = match page {
                    Ok(page) => page.items.into_iter().map(Ok).collect(),
                    Err(error) => {
                        *failed = true;
                        vec![Err(error)]
                    }
                };
                futures_util::future::ready(Some(futures_util::stream::iter(items)))
            })
            .flatten()
    }
}
