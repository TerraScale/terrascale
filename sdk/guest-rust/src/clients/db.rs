use std::marker::PhantomData;

use serde::de::DeserializeOwned;
use serde::{Deserialize, Serialize};
use serde_json::{Map, Value};

use crate::error::{Error, Result};
use crate::host::{call_frame, call_required, HostFn};

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Document<T> {
    pub id: String,
    #[serde(default)]
    pub created_at: String,
    #[serde(default)]
    pub updated_at: String,
    pub data: T,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ReadOptions {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub select: Option<Vec<String>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub include: Option<Vec<String>>,
}

impl ReadOptions {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn select<I, S>(mut self, fields: I) -> Self
    where
        I: IntoIterator<Item = S>,
        S: Into<String>,
    {
        self.select = Some(fields.into_iter().map(Into::into).collect());
        self
    }

    pub fn include<I, S>(mut self, relations: I) -> Self
    where
        I: IntoIterator<Item = S>,
        S: Into<String>,
    {
        self.include = Some(relations.into_iter().map(Into::into).collect());
        self
    }
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct UpdateOptions {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub replace: Option<bool>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub expected_updated_at: Option<String>,
}

impl UpdateOptions {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn replace(mut self, replace: bool) -> Self {
        self.replace = Some(replace);
        self
    }

    pub fn expected_updated_at(mut self, updated_at: impl Into<String>) -> Self {
        self.expected_updated_at = Some(updated_at.into());
        self
    }
}

#[derive(Debug, Clone, Default, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct QueryRequest {
    #[serde(rename = "where", skip_serializing_if = "Option::is_none")]
    pub where_filter: Option<Value>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub sort: Option<Value>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub limit: Option<u32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub cursor: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub select: Option<Vec<String>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub include: Option<Vec<String>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub total: Option<bool>,
}

impl QueryRequest {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn where_filter(mut self, filter: Value) -> Self {
        self.where_filter = Some(filter);
        self
    }

    pub fn sort(mut self, sort: Value) -> Self {
        self.sort = Some(sort);
        self
    }

    pub fn limit(mut self, limit: u32) -> Self {
        self.limit = Some(limit);
        self
    }

    pub fn cursor(mut self, cursor: impl Into<String>) -> Self {
        self.cursor = Some(cursor.into());
        self
    }

    pub fn select<I, S>(mut self, fields: I) -> Self
    where
        I: IntoIterator<Item = S>,
        S: Into<String>,
    {
        self.select = Some(fields.into_iter().map(Into::into).collect());
        self
    }

    pub fn include<I, S>(mut self, relations: I) -> Self
    where
        I: IntoIterator<Item = S>,
        S: Into<String>,
    {
        self.include = Some(relations.into_iter().map(Into::into).collect());
        self
    }

    pub fn total(mut self, include_total: bool) -> Self {
        self.total = Some(include_total);
        self
    }
}

#[derive(Debug, Clone, PartialEq, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct QueryPage<T> {
    pub items: Vec<Document<T>>,
    #[serde(default)]
    pub next_cursor: Option<String>,
    #[serde(default)]
    pub total: Option<u64>,
}

#[derive(Debug, Clone, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DeleteResult {
    pub deleted: bool,
}

#[derive(Debug, Clone, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct BulkInsertResult {
    pub count: usize,
    #[serde(default)]
    pub ids: Vec<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct BulkCount {
    pub count: usize,
}

#[derive(Debug, Clone, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TenantResolution {
    pub tenant_id: String,
    #[serde(default)]
    pub external_id: String,
    pub database: String,
}

#[derive(Debug, Clone, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct TransactionOp {
    pub op: &'static str,
    pub collection: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub id: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub data: Option<Value>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub expected_updated_at: Option<String>,
}

impl TransactionOp {
    pub fn insert<T: Serialize>(
        collection: impl Into<String>,
        id: Option<impl Into<String>>,
        data: &T,
    ) -> Result<Self> {
        Ok(Self {
            op: "insert",
            collection: collection.into(),
            id: id.map(Into::into),
            data: Some(serde_json::to_value(data)?),
            expected_updated_at: None,
        })
    }

    pub fn update<T: Serialize>(
        collection: impl Into<String>,
        id: impl Into<String>,
        data: &T,
        expected_updated_at: Option<impl Into<String>>,
    ) -> Result<Self> {
        Ok(Self {
            op: "update",
            collection: collection.into(),
            id: Some(id.into()),
            data: Some(serde_json::to_value(data)?),
            expected_updated_at: expected_updated_at.map(Into::into),
        })
    }

    pub fn upsert<T: Serialize>(
        collection: impl Into<String>,
        id: impl Into<String>,
        data: &T,
    ) -> Result<Self> {
        Ok(Self {
            op: "upsert",
            collection: collection.into(),
            id: Some(id.into()),
            data: Some(serde_json::to_value(data)?),
            expected_updated_at: None,
        })
    }

    pub fn delete(
        collection: impl Into<String>,
        id: impl Into<String>,
        expected_updated_at: Option<impl Into<String>>,
    ) -> Self {
        Self {
            op: "delete",
            collection: collection.into(),
            id: Some(id.into()),
            data: None,
            expected_updated_at: expected_updated_at.map(Into::into),
        }
    }
}

#[derive(Debug, Clone, PartialEq, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TransactionResultItem {
    #[serde(default)]
    pub collection: String,
    #[serde(default)]
    pub id: String,
    #[serde(default)]
    pub missing: bool,
    #[serde(default)]
    pub updated_at: Option<String>,
    #[serde(default)]
    pub document: Option<Value>,
}

#[derive(Debug, Clone, PartialEq, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TransactionResponse {
    pub results: Vec<TransactionResultItem>,
}

#[derive(Debug, Clone)]
pub struct Db {
    binding: String,
}

impl Db {
    pub fn new(binding: impl Into<String>) -> Self {
        Self {
            binding: binding.into(),
        }
    }

    pub fn main() -> Self {
        Self::new("main")
    }

    pub fn binding(&self) -> &str {
        &self.binding
    }

    pub fn collection<T>(&self, name: impl Into<String>) -> Collection<T> {
        Collection {
            database: self.binding.clone(),
            name: name.into(),
            marker: PhantomData,
        }
    }

    pub fn transaction(
        &self,
        operations: Vec<TransactionOp>,
        return_documents: bool,
    ) -> Result<TransactionResponse> {
        #[derive(Serialize)]
        #[serde(rename_all = "camelCase")]
        struct Req<'a> {
            op: &'static str,
            database: &'a str,
            operations: Vec<TransactionOp>,
            return_documents: bool,
        }
        let req = Req {
            op: "transaction",
            database: &self.binding,
            operations,
            return_documents,
        };
        let (res, _) = call_required(HostFn::Db, &req, &[])?;
        Ok(res)
    }

    pub fn tenant(&self, external_id: Option<&str>) -> Result<TenantResolution> {
        #[derive(Serialize)]
        #[serde(rename_all = "camelCase")]
        struct Req<'a> {
            op: &'static str,
            database: &'a str,
            #[serde(skip_serializing_if = "Option::is_none")]
            external_id: Option<&'a str>,
        }
        let req = Req {
            op: "tenant",
            database: &self.binding,
            external_id,
        };
        let (res, _) = call_required(HostFn::Db, &req, &[])?;
        Ok(res)
    }
}

#[derive(Debug)]
pub struct Collection<T> {
    database: String,
    name: String,
    marker: PhantomData<fn() -> T>,
}

impl<T> Clone for Collection<T> {
    fn clone(&self) -> Self {
        Self {
            database: self.database.clone(),
            name: self.name.clone(),
            marker: PhantomData,
        }
    }
}

impl<T> Collection<T> {
    pub fn name(&self) -> &str {
        &self.name
    }

    pub fn database(&self) -> &str {
        &self.database
    }

    fn merge_body(&self, op: &'static str, body: Value) -> Result<Value> {
        let mut map = match body {
            Value::Object(m) => m,
            Value::Null => Map::new(),
            _ => {
                return Err(Error::invalid_request(
                    "database request body must be an object",
                ));
            }
        };
        map.insert("op".to_owned(), Value::String(op.to_owned()));
        map.insert("database".to_owned(), Value::String(self.database.clone()));
        map.insert("collection".to_owned(), Value::String(self.name.clone()));
        Ok(Value::Object(map))
    }
}

impl<T: DeserializeOwned> Collection<T> {
    pub fn get(&self, id: &str) -> Result<Option<Document<T>>> {
        self.get_with(id, &ReadOptions::default())
    }

    pub fn get_with(&self, id: &str, options: &ReadOptions) -> Result<Option<Document<T>>> {
        #[derive(Serialize)]
        #[serde(rename_all = "camelCase")]
        struct Req<'a> {
            op: &'static str,
            database: &'a str,
            collection: &'a str,
            id: &'a str,
            #[serde(skip_serializing_if = "Option::is_none")]
            select: &'a Option<Vec<String>>,
            #[serde(skip_serializing_if = "Option::is_none")]
            include: &'a Option<Vec<String>>,
        }
        let req = Req {
            op: "get",
            database: &self.database,
            collection: &self.name,
            id,
            select: &options.select,
            include: &options.include,
        };
        let (doc, _) = call_frame::<_, Document<T>>(HostFn::Db, &req, &[])?;
        Ok(doc)
    }

    pub fn get_many(&self, ids: &[&str]) -> Result<Vec<Option<Document<T>>>> {
        #[derive(Serialize)]
        #[serde(rename_all = "camelCase")]
        struct Req<'a> {
            op: &'static str,
            database: &'a str,
            collection: &'a str,
            ids: &'a [&'a str],
        }
        let req = Req {
            op: "getMany",
            database: &self.database,
            collection: &self.name,
            ids,
        };
        let (docs, _) = call_required(HostFn::Db, &req, &[])?;
        Ok(docs)
    }

    pub fn query(&self, query: &QueryRequest) -> Result<QueryPage<T>> {
        let mut req = Map::new();
        req.insert("op".to_owned(), Value::String("query".to_owned()));
        req.insert("database".to_owned(), Value::String(self.database.clone()));
        req.insert("collection".to_owned(), Value::String(self.name.clone()));
        if let Value::Object(fields) = serde_json::to_value(query)? {
            for (k, v) in fields {
                req.insert(k, v);
            }
        }
        let (page, _) = call_required(HostFn::Db, &Value::Object(req), &[])?;
        Ok(page)
    }

    pub fn search_with(&self, request: &super::SearchRequest) -> Result<QueryPage<T>> {
        self.search(serde_json::to_value(request)?)
    }

    pub fn aggregate_as<Row: DeserializeOwned>(
        &self, request: &super::AggregateRequest,
    ) -> Result<super::AggregateResponse<Row>> {
        let meta = self.merge_body("aggregate", serde_json::to_value(request)?)?;
        call_required(HostFn::Db, &meta, &[]).map(|(rows, _)| rows)
    }

    pub fn search(&self, body: Value) -> Result<QueryPage<T>> {
        let req = self.merge_body("search", body)?;
        let (page, _) = call_required(HostFn::Db, &req, &[])?;
        Ok(page)
    }

    pub fn aggregate(&self, body: Value) -> Result<Value> {
        let req = self.merge_body("aggregate", body)?;
        let (value, _) = call_required(HostFn::Db, &req, &[])?;
        Ok(value)
    }

    pub fn vector_search_with(
        &self,
        request: &super::VectorSearchRequest,
    ) -> Result<super::VectorSearchResponse> {
        let meta = self.merge_body("vectorSearch", serde_json::to_value(request)?)?;
        call_required(HostFn::Db, &meta, &[]).map(|(hits, _)| hits)
    }

    pub fn vector_search(&self, body: Value) -> Result<Value> {
        let req = self.merge_body("vectorSearch", body)?;
        let (value, _) = call_required(HostFn::Db, &req, &[])?;
        Ok(value)
    }
}

impl<T: Serialize + DeserializeOwned> Collection<T> {
    pub fn insert(&self, data: &T) -> Result<Document<T>> {
        self.insert_internal(None, data)
    }

    pub fn insert_with_id(&self, id: &str, data: &T) -> Result<Document<T>> {
        self.insert_internal(Some(id), data)
    }

    fn insert_internal(&self, id: Option<&str>, data: &T) -> Result<Document<T>> {
        #[derive(Serialize)]
        #[serde(rename_all = "camelCase")]
        struct Req<'a, D> {
            op: &'static str,
            database: &'a str,
            collection: &'a str,
            #[serde(skip_serializing_if = "Option::is_none")]
            id: Option<&'a str>,
            data: &'a D,
        }
        let req = Req {
            op: "insert",
            database: &self.database,
            collection: &self.name,
            id,
            data,
        };
        let (doc, _) = call_required(HostFn::Db, &req, &[])?;
        Ok(doc)
    }

    pub fn upsert(&self, id: &str, data: &T) -> Result<Document<T>> {
        #[derive(Serialize)]
        #[serde(rename_all = "camelCase")]
        struct Req<'a, D> {
            op: &'static str,
            database: &'a str,
            collection: &'a str,
            id: &'a str,
            data: &'a D,
        }
        let req = Req {
            op: "upsert",
            database: &self.database,
            collection: &self.name,
            id,
            data,
        };
        let (doc, _) = call_required(HostFn::Db, &req, &[])?;
        Ok(doc)
    }

    pub fn update<P: Serialize>(&self, id: &str, patch: &P) -> Result<Document<T>> {
        self.update_with(id, patch, &UpdateOptions::default())
    }

    pub fn update_with<P: Serialize>(
        &self,
        id: &str,
        patch: &P,
        options: &UpdateOptions,
    ) -> Result<Document<T>> {
        #[derive(Serialize)]
        #[serde(rename_all = "camelCase")]
        struct Req<'a, P> {
            op: &'static str,
            database: &'a str,
            collection: &'a str,
            id: &'a str,
            data: &'a P,
            #[serde(skip_serializing_if = "Option::is_none")]
            replace: Option<bool>,
            #[serde(skip_serializing_if = "Option::is_none")]
            expected_updated_at: &'a Option<String>,
        }
        let req = Req {
            op: "update",
            database: &self.database,
            collection: &self.name,
            id,
            data: patch,
            replace: options.replace,
            expected_updated_at: &options.expected_updated_at,
        };
        let (doc, _) = call_required(HostFn::Db, &req, &[])?;
        Ok(doc)
    }

    pub fn bulk_insert(&self, items: &[T]) -> Result<BulkInsertResult> {
        #[derive(Serialize)]
        #[serde(rename_all = "camelCase")]
        struct Req<'a, D> {
            op: &'static str,
            database: &'a str,
            collection: &'a str,
            items: &'a [D],
        }
        let req = Req {
            op: "bulkInsert",
            database: &self.database,
            collection: &self.name,
            items,
        };
        let (res, _) = call_required(HostFn::Db, &req, &[])?;
        Ok(res)
    }
}

impl<T> Collection<T> {
    pub fn delete(&self, id: &str) -> Result<DeleteResult> {
        self.delete_if(id, None)
    }

    pub fn delete_if(&self, id: &str, expected_updated_at: Option<&str>) -> Result<DeleteResult> {
        #[derive(Serialize)]
        #[serde(rename_all = "camelCase")]
        struct Req<'a> {
            op: &'static str,
            database: &'a str,
            collection: &'a str,
            id: &'a str,
            #[serde(skip_serializing_if = "Option::is_none")]
            expected_updated_at: Option<&'a str>,
        }
        let req = Req {
            op: "delete",
            database: &self.database,
            collection: &self.name,
            id,
            expected_updated_at,
        };
        let (res, _) = call_required(HostFn::Db, &req, &[])?;
        Ok(res)
    }

    pub fn bulk_update<P: Serialize>(&self, where_filter: Value, data: &P) -> Result<BulkCount> {
        #[derive(Serialize)]
        #[serde(rename_all = "camelCase")]
        struct Req<'a, P> {
            op: &'static str,
            database: &'a str,
            collection: &'a str,
            #[serde(rename = "where")]
            where_filter: Value,
            data: &'a P,
        }
        let req = Req {
            op: "bulkUpdate",
            database: &self.database,
            collection: &self.name,
            where_filter,
            data,
        };
        let (res, _) = call_required(HostFn::Db, &req, &[])?;
        Ok(res)
    }

    pub fn bulk_delete(&self, where_filter: Value) -> Result<BulkCount> {
        #[derive(Serialize)]
        #[serde(rename_all = "camelCase")]
        struct Req<'a> {
            op: &'static str,
            database: &'a str,
            collection: &'a str,
            #[serde(rename = "where")]
            where_filter: Value,
        }
        let req = Req {
            op: "bulkDelete",
            database: &self.database,
            collection: &self.name,
            where_filter,
        };
        let (res, _) = call_required(HostFn::Db, &req, &[])?;
        Ok(res)
    }
}

#[derive(Debug, Clone, Copy, Serialize)]
pub enum Comparison {
    Eq,
    Neq,
    Gt,
    Gte,
    Lt,
    Lte,
}

impl QueryRequest {
    pub fn compare(mut self, field: &str, op: Comparison, value: impl Into<Value>) -> Self {
        let condition = serde_json::json!({"field":field,"op":op,"value":value.into()});
        self.where_filter = Some(match self.where_filter {
            Some(previous) => serde_json::json!({"op":"And","children":[previous,condition]}),
            None => condition,
        });
        self
    }

    pub fn where_eq(self, field: &str, value: impl Into<Value>) -> Self {
        self.compare(field, Comparison::Eq, value)
    }
}

impl<T: DeserializeOwned> Collection<T> {
    pub fn pages(&self, query: QueryRequest) -> impl Iterator<Item = Result<QueryPage<T>>> + '_ {
        let mut next = Some(query);
        std::iter::from_fn(move || {
            let mut request = next.take()?;
            let page = self.query(&request);
            if let Ok(result) = &page {
                if let Some(cursor) = result.next_cursor.as_ref().filter(|c| !c.is_empty()) {
                    request.cursor = Some(cursor.clone());
                    next = Some(request);
                }
            }
            Some(page)
        })
    }
}
