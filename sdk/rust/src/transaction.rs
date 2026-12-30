use serde::{Deserialize, Serialize};
use serde_json::value::RawValue;
use serde_json::{Map, Number, Value};
use std::collections::BTreeMap;
use std::sync::OnceLock;

use crate::database::Database;
use crate::enums::TransactionOpKind;
use crate::error::{SdkError, SdkResult};
use crate::filter::write_json_str;
use crate::models::{TransactionOperation, TransactionRequest, TransactionResponse};
use crate::queue::{check_resource_name, encode_message, SendOptions};
use crate::transport::RequestOptions;
use crate::unset::{contains_unset_key, encode_patch};

const BODY_START: &[u8] = b"{\"operations\":[";
const GUARDED_REQUEST: &str = "This transaction has checks, versions, if_exists or return_documents(false), which a TransactionRequest cannot hold; run it with commit() or send encode_body().";

#[derive(Debug, Clone, Default, PartialEq, Eq)]
#[non_exhaustive]
pub struct TransactionWriteOptions {
    pub if_updated_at: Option<String>,
    pub if_exists: bool,
}

impl TransactionWriteOptions {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn if_updated_at(mut self, version: impl Into<String>) -> Self {
        self.if_updated_at = Some(version.into());
        self
    }

    pub fn if_exists(mut self) -> Self {
        self.if_exists = true;
        self
    }

    fn problem(&self, op: TransactionOpKind) -> Option<SdkError> {
        if self.if_updated_at.as_deref().is_some_and(|version| version.trim().is_empty()) {
            return Some(SdkError::validation_error("if_updated_at must not be blank."));
        }
        (self.if_exists && op != TransactionOpKind::Delete).then(|| SdkError::validation_error("Only delete accepts if_exists."))
    }
}

#[derive(Debug, Clone)]
pub struct TransactionBuilder {
    database: Option<Database>,
    body: Vec<u8>,
    count: usize,
    guarded: bool,
    return_documents: bool,
    view: OnceLock<Vec<TransactionOperation>>,
    error: Option<SdkError>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct EncodedOperation<'a> {
    op: TransactionOpKind,
    collection: String,
    id: Option<String>,
    if_updated_at: Option<String>,
    #[serde(default)]
    if_exists: bool,
    #[serde(borrow)]
    data: Option<&'a RawValue>,
}

fn exact_number(text: &str) -> Option<Number> {
    text.parse::<u64>()
        .map(Number::from)
        .or_else(|_| text.parse::<i64>().map(Number::from))
        .ok()
        .or_else(|| text.parse::<f64>().ok().and_then(Number::from_f64))
}

fn exact_value(raw: &RawValue) -> Value {
    let text = raw.get();
    match text.as_bytes().first() {
        Some(b'{') => serde_json::from_str::<BTreeMap<String, &RawValue>>(text)
            .map(|fields| Value::Object(fields.into_iter().map(|(key, value)| (key, exact_value(value))).collect::<Map<_, _>>())),
        Some(b'[') => serde_json::from_str::<Vec<&RawValue>>(text).map(|items| Value::Array(items.into_iter().map(exact_value).collect())),
        Some(b'-' | b'0'..=b'9') => Ok(exact_number(text).map_or(Value::Null, Value::Number)),
        _ => serde_json::from_str(text),
    }
    .unwrap_or_default()
}

const fn op_name(op: TransactionOpKind) -> &'static [u8] {
    match op {
        TransactionOpKind::Create => b"{\"op\":\"Create\",\"collection\":",
        TransactionOpKind::Update => b"{\"op\":\"Update\",\"collection\":",
        TransactionOpKind::Upsert => b"{\"op\":\"Upsert\",\"collection\":",
        TransactionOpKind::Delete => b"{\"op\":\"Delete\",\"collection\":",
        TransactionOpKind::Enqueue => b"{\"op\":\"Enqueue\",\"collection\":",
        TransactionOpKind::Ack => b"{\"op\":\"Ack\",\"collection\":",
        TransactionOpKind::Publish => b"{\"op\":\"Publish\",\"collection\":",
        TransactionOpKind::Check => b"{\"op\":\"Check\",\"collection\":",
        TransactionOpKind::Unknown => b"{\"op\":\"Unknown\",\"collection\":",
    }
}

fn write_document<D: Serialize + ?Sized>(out: &mut Vec<u8>, data: &D, label: &str) -> SdkResult<()> {
    let start = out.len();
    serde_json::to_writer(&mut *out, data).map_err(|e| SdkError::invalid_document(format!("{label} could not be serialized: {e}")))?;
    if out.get(start) == Some(&b'{') {
        Ok(())
    } else {
        Err(SdkError::invalid_document(format!("{label} must be a JSON object.")))
    }
}

fn write_patch<D: Serialize + ?Sized>(out: &mut Vec<u8>, patch: &D, unset: &[String]) -> SdkResult<()> {
    let start = out.len();
    if unset.is_empty() {
        write_document(out, patch, "Update patch")?;
        if !out.get(start..).is_some_and(contains_unset_key) {
            return Ok(());
        }
        out.truncate(start);
    }
    out.extend_from_slice(&encode_patch(patch, unset, "Update patch")?);
    Ok(())
}

impl TransactionBuilder {
    fn with_database(database: Option<Database>) -> Self {
        Self { database, body: Vec::new(), count: 0, guarded: false, return_documents: true, view: OnceLock::new(), error: None }
    }

    pub fn detached() -> Self {
        Self::with_database(None)
    }

    pub(crate) fn bound(database: Database) -> Self {
        Self::with_database(Some(database))
    }

    pub fn len(&self) -> usize {
        self.count
    }

    pub fn is_empty(&self) -> bool {
        self.count == 0
    }

    pub fn operations(&self) -> &[TransactionOperation] {
        self.view.get_or_init(|| self.decode(false))
    }

    pub fn validation_error(&self) -> Option<&SdkError> {
        self.error.as_ref()
    }

    fn decode(&self, hide_guarded: bool) -> Vec<TransactionOperation> {
        if self.count == 0 {
            return Vec::new();
        }
        let list = self.body.get(BODY_START.len() - 1..).unwrap_or_default();
        let mut closed = Vec::with_capacity(list.len() + 1);
        closed.extend_from_slice(list);
        closed.push(b']');
        serde_json::from_slice::<Vec<EncodedOperation<'_>>>(&closed)
            .unwrap_or_default()
            .into_iter()
            .map(|item| TransactionOperation {
                op: if hide_guarded && (item.if_updated_at.is_some() || item.if_exists) { TransactionOpKind::Unknown } else { item.op },
                collection: item.collection,
                id: item.id,
                data: item.data.map(exact_value),
            })
            .collect()
    }

    fn reject(mut self, error: SdkError) -> Self {
        if self.error.is_none() {
            self.error = Some(error);
        }
        self
    }

    fn push<F>(mut self, op: TransactionOpKind, collection: &str, id: Option<&str>, options: Option<&TransactionWriteOptions>, data: Option<F>) -> Self
    where
        F: FnOnce(&mut Vec<u8>) -> SdkResult<()>,
    {
        if let Some(error) = options.and_then(|o| o.problem(op)) {
            return self.reject(error);
        }
        let version = options.and_then(|o| o.if_updated_at.as_deref());
        let if_exists = options.is_some_and(|o| o.if_exists);
        if self.body.is_empty() {
            self.body.reserve(256);
            self.body.extend_from_slice(BODY_START);
        }
        let mark = self.body.len();
        let out = &mut self.body;
        if self.count > 0 {
            out.push(b',');
        }
        out.extend_from_slice(op_name(op));
        write_json_str(out, collection);
        if let Some(id) = id {
            out.extend_from_slice(b",\"id\":");
            write_json_str(out, id);
        }
        if let Some(version) = version {
            out.extend_from_slice(b",\"ifUpdatedAt\":");
            write_json_str(out, version);
        }
        if if_exists {
            out.extend_from_slice(b",\"ifExists\":true");
        }
        if let Some(write) = data {
            out.extend_from_slice(b",\"data\":");
            if let Err(error) = write(out) {
                out.truncate(mark);
                return self.reject(error);
            }
        }
        out.push(b'}');
        self.count += 1;
        self.guarded |= version.is_some() || if_exists;
        self.view.take();
        self
    }

    fn push_bare(self, op: TransactionOpKind, collection: &str, id: &str, options: Option<&TransactionWriteOptions>) -> Self {
        self.push(op, collection, Some(id), options, None::<fn(&mut Vec<u8>) -> SdkResult<()>>)
    }

    fn push_update<D: Serialize + ?Sized>(self, collection: &str, id: &str, patch: &D, unset: &[String], options: Option<&TransactionWriteOptions>) -> Self {
        self.push(TransactionOpKind::Update, collection, Some(id), options, Some(|out: &mut Vec<u8>| write_patch(out, patch, unset)))
    }

    fn push_document<D: Serialize + ?Sized>(self, op: TransactionOpKind, collection: &str, id: Option<&str>, data: &D, options: Option<&TransactionWriteOptions>) -> Self {
        self.push(op, collection, id, options, Some(|out: &mut Vec<u8>| write_document(out, data, "Transaction document")))
    }

    pub fn create<D: Serialize + ?Sized>(self, collection: &str, data: &D, id: Option<&str>) -> Self {
        self.push_document(TransactionOpKind::Create, collection, id, data, None)
    }

    pub fn update<D: Serialize + ?Sized>(self, collection: &str, id: &str, patch: &D, unset: &[String]) -> Self {
        self.push_update(collection, id, patch, unset, None)
    }

    pub fn update_with<D: Serialize + ?Sized>(self, collection: &str, id: &str, patch: &D, unset: &[String], options: &TransactionWriteOptions) -> Self {
        self.push_update(collection, id, patch, unset, Some(options))
    }

    pub fn upsert<D: Serialize + ?Sized>(self, collection: &str, id: &str, data: &D) -> Self {
        self.push_document(TransactionOpKind::Upsert, collection, Some(id), data, None)
    }

    pub fn upsert_with<D: Serialize + ?Sized>(self, collection: &str, id: &str, data: &D, options: &TransactionWriteOptions) -> Self {
        self.push_document(TransactionOpKind::Upsert, collection, Some(id), data, Some(options))
    }

    pub fn delete(self, collection: &str, id: &str) -> Self {
        self.push_bare(TransactionOpKind::Delete, collection, id, None)
    }

    pub fn delete_with(self, collection: &str, id: &str, options: &TransactionWriteOptions) -> Self {
        self.push_bare(TransactionOpKind::Delete, collection, id, Some(options))
    }

    pub fn check(self, collection: &str, id: &str, if_updated_at: &str) -> Self {
        if id.is_empty() || if_updated_at.trim().is_empty() {
            return self.reject(SdkError::validation_error("Check requires id and if_updated_at."));
        }
        self.push_bare(TransactionOpKind::Check, collection, id, Some(&TransactionWriteOptions::new().if_updated_at(if_updated_at)))
    }

    pub fn enqueue<B: Serialize + ?Sized>(self, queue: &str, body: &B, options: Option<&SendOptions>) -> Self {
        let encoded = check_resource_name("Queue", queue).and_then(|()| encode_message(body, options.unwrap_or(&SendOptions::default())));
        match encoded {
            Ok(wire) => self.push(TransactionOpKind::Enqueue, queue, None, None, Some(|out: &mut Vec<u8>| write_document(out, &wire, "Queue message"))),
            Err(error) => self.reject(error),
        }
    }

    pub fn publish<B: Serialize + ?Sized>(self, topic: &str, body: &B, options: Option<&SendOptions>) -> Self {
        let encoded = check_resource_name("Topic", topic).and_then(|()| encode_message(body, options.unwrap_or(&SendOptions::default())));
        match encoded {
            Ok(wire) => self.push(TransactionOpKind::Publish, topic, None, None, Some(|out: &mut Vec<u8>| write_document(out, &wire, "Topic message"))),
            Err(error) => self.reject(error),
        }
    }

    pub fn ack(self, queue: &str, id: &str, lease: &str) -> Self {
        if let Err(error) = check_resource_name("Queue", queue) {
            return self.reject(error);
        }
        if id.is_empty() || lease.is_empty() {
            return self.reject(SdkError::validation_error("Ack requires id and lease."));
        }
        let write = |out: &mut Vec<u8>| {
            out.extend_from_slice(b"{\"lease\":");
            write_json_str(out, lease);
            out.push(b'}');
            Ok(())
        };
        self.push(TransactionOpKind::Ack, queue, Some(id), None, Some(write))
    }

    pub fn return_documents(mut self, enabled: bool) -> Self {
        self.return_documents = enabled;
        self
    }

    pub fn to_request(&self) -> TransactionRequest {
        TransactionRequest { operations: if self.guarded { self.decode(true) } else { self.operations().to_vec() } }
    }

    pub fn try_to_request(&self) -> SdkResult<TransactionRequest> {
        if let Some(error) = &self.error {
            return Err(error.clone());
        }
        if self.guarded || !self.return_documents {
            return Err(SdkError::validation_error(GUARDED_REQUEST));
        }
        Ok(self.to_request())
    }

    fn finish(mut body: Vec<u8>, return_documents: bool) -> Vec<u8> {
        if body.is_empty() {
            body.extend_from_slice(BODY_START);
        }
        body.extend_from_slice(if return_documents { b"]}" } else { b"],\"returnDocuments\":false}" });
        body
    }

    pub fn encode_body(&self) -> SdkResult<Vec<u8>> {
        match &self.error {
            Some(error) => Err(error.clone()),
            None => Ok(Self::finish(self.body.clone(), self.return_documents)),
        }
    }

    pub async fn commit(self, options: Option<&RequestOptions>) -> SdkResult<TransactionResponse> {
        if let Some(error) = self.error {
            return Err(error);
        }
        let database = self
            .database
            .ok_or_else(|| SdkError::validation_error("Detached transaction builders cannot be committed directly."))?;
        database.run_encoded_transaction(Self::finish(self.body, self.return_documents), options).await
    }
}
