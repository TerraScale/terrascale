use serde::Serialize;
use serde_json::Value;

use crate::database::Database;
use crate::enums::TransactionOpKind;
use crate::error::{SdkError, SdkResult};
use crate::models::{TransactionOperation, TransactionRequest, TransactionResponse};
use crate::queue::{check_resource_name, encode_message, SendOptions};
use crate::transport::RequestOptions;
use crate::unset::{merge_unset_patch, to_object};

#[derive(Debug, Clone)]
pub struct TransactionBuilder {
    database: Option<Database>,
    operations: Vec<TransactionOperation>,
    error: Option<SdkError>,
}

impl TransactionBuilder {
    pub fn detached() -> Self {
        Self { database: None, operations: Vec::new(), error: None }
    }

    pub(crate) fn bound(database: Database) -> Self {
        Self { database: Some(database), operations: Vec::new(), error: None }
    }

    pub fn len(&self) -> usize {
        self.operations.len()
    }

    pub fn is_empty(&self) -> bool {
        self.operations.is_empty()
    }

    pub fn operations(&self) -> &[TransactionOperation] {
        &self.operations
    }

    pub fn validation_error(&self) -> Option<&SdkError> {
        self.error.as_ref()
    }

    fn reject(mut self, error: SdkError) -> Self {
        if self.error.is_none() {
            self.error = Some(error);
        }
        self
    }

    fn push(mut self, op: TransactionOpKind, collection: &str, id: Option<&str>, data: Option<Value>) -> Self {
        self.operations.push(TransactionOperation {
            op,
            collection: collection.to_owned(),
            id: id.map(str::to_owned),
            data,
        });
        self
    }

    fn push_document<D: Serialize + ?Sized>(self, op: TransactionOpKind, collection: &str, id: Option<&str>, data: &D) -> Self {
        match to_object(data, "Transaction document") {
            Ok(object) => self.push(op, collection, id, Some(Value::Object(object))),
            Err(error) => self.reject(error),
        }
    }

    pub fn create<D: Serialize + ?Sized>(self, collection: &str, data: &D, id: Option<&str>) -> Self {
        self.push_document(TransactionOpKind::Create, collection, id, data)
    }

    pub fn update<D: Serialize + ?Sized>(self, collection: &str, id: &str, patch: &D, unset: &[String]) -> Self {
        let merged = to_object(patch, "Update patch").and_then(|object| merge_unset_patch(object, unset));
        match merged {
            Ok(object) => self.push(TransactionOpKind::Update, collection, Some(id), Some(Value::Object(object))),
            Err(error) => self.reject(error),
        }
    }

    pub fn upsert<D: Serialize + ?Sized>(self, collection: &str, id: &str, data: &D) -> Self {
        self.push_document(TransactionOpKind::Upsert, collection, Some(id), data)
    }

    pub fn delete(self, collection: &str, id: &str) -> Self {
        self.push(TransactionOpKind::Delete, collection, Some(id), None)
    }

    pub fn enqueue<B: Serialize + ?Sized>(self, queue: &str, body: &B, options: Option<&SendOptions>) -> Self {
        let encoded = check_resource_name("Queue", queue)
            .and_then(|()| encode_message(body, options.unwrap_or(&SendOptions::default())))
            .and_then(|wire| {
                serde_json::to_value(wire).map_err(|e| SdkError::invalid_document(format!("Queue message could not be encoded as JSON: {e}")))
            });
        match encoded {
            Ok(data) => self.push(TransactionOpKind::Enqueue, queue, None, Some(data)),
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
        self.push(TransactionOpKind::Ack, queue, Some(id), Some(serde_json::json!({ "lease": lease })))
    }

    pub fn to_request(&self) -> TransactionRequest {
        TransactionRequest { operations: self.operations.clone() }
    }

    pub async fn commit(self, options: Option<&RequestOptions>) -> SdkResult<TransactionResponse> {
        if let Some(error) = self.error {
            return Err(error);
        }
        let database = self
            .database
            .ok_or_else(|| SdkError::validation_error("Detached transaction builders cannot be committed directly."))?;
        let request = TransactionRequest { operations: self.operations };
        database.run_transaction(&request, options).await
    }
}
