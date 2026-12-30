use serde::de::DeserializeOwned;
use serde_json::json;

use crate::collection::Collection;
use crate::enums::TransactionOpKind;
use crate::error::{SdkError, SdkResult};
use crate::files::{content_disposition_file_name, DownloadedObject};
use crate::live::{LiveSession, LiveSessionOptions};
use crate::models::{
    BackupInfo, BackupList, CollectionDefinition, CreateCollectionRequest, DatabaseDetails, DatabaseStorageStatus,
    DeletedResponse, EvictDatabaseResponse, HydrateDatabaseResponse, ItemsEnvelope, RestoreBackupResponse,
    TransactionRequest, TransactionResponse,
};
use crate::path::scoped_path;
use crate::realtime::{ChangeSubscription, SubscribeOptions};
use crate::schema::CollectionSchema;
use crate::transaction::TransactionBuilder;
use crate::transport::{Call, RequestOptions, Transport};

#[derive(Debug)]
pub struct DownloadedBackup {
    pub backup_id: String,
    pub sha256: Option<String>,
    pub file_name: Option<String>,
    pub object: DownloadedObject,
}

#[derive(Debug, Clone)]
pub struct Database {
    transport: Transport,
    project_id: Option<String>,
    name: String,
}

impl Database {
    pub(crate) fn new(transport: Transport, project_id: Option<String>, name: String) -> Self {
        Self { transport, project_id: project_id.filter(|p| !p.is_empty()), name }
    }

    pub fn name(&self) -> &str {
        &self.name
    }

    pub fn project_id(&self) -> Option<&str> {
        self.project_id.as_deref()
    }

    pub fn project_inferred(&self) -> bool {
        self.project_id.is_none()
    }

    pub(crate) fn transport(&self) -> &Transport {
        &self.transport
    }

    pub(crate) fn path(&self, rest: &[&str]) -> SdkResult<String> {
        let mut segments = Vec::with_capacity(rest.len() + 2);
        segments.push("databases");
        segments.push(self.name.as_str());
        segments.extend_from_slice(rest);
        scoped_path(self.project_id.as_deref(), &segments)
    }

    pub fn collection<T>(&self, name: &str) -> Collection<T> {
        Collection::new(self.transport.clone(), self.project_id.clone(), self.name.clone(), name.to_owned())
    }

    pub fn live(&self, options: LiveSessionOptions) -> LiveSession {
        LiveSession::new(self.clone(), options)
    }

    pub fn subscribe<T: DeserializeOwned>(&self, options: SubscribeOptions) -> SdkResult<ChangeSubscription<T>> {
        ChangeSubscription::new(self.transport.clone(), self.path(&["events"])?, options, true)
    }

    pub async fn get(&self, options: Option<&RequestOptions>) -> SdkResult<DatabaseDetails> {
        self.transport.json(Call::get(self.path(&[])?, options)).await
    }

    pub async fn list_collections(&self, options: Option<&RequestOptions>) -> SdkResult<Vec<CollectionDefinition>> {
        let envelope: ItemsEnvelope<CollectionDefinition> = self.transport.json(Call::get(self.path(&["collections"])?, options)).await?;
        Ok(envelope.items)
    }

    pub async fn create_collection(&self, schema: &CollectionSchema, options: Option<&RequestOptions>) -> SdkResult<CollectionDefinition> {
        self.create_collection_raw(&schema.to_create_request(), options).await
    }

    pub async fn create_collection_raw(&self, request: &CreateCollectionRequest, options: Option<&RequestOptions>) -> SdkResult<CollectionDefinition> {
        self.transport.json(Call::post(self.path(&["collections"])?, options).json(request)?).await
    }

    pub async fn get_collection(&self, name: &str, options: Option<&RequestOptions>) -> SdkResult<CollectionDefinition> {
        self.transport.json(Call::get(self.path(&["collections", name])?, options)).await
    }

    pub async fn drop_collection(&self, name: &str, options: Option<&RequestOptions>) -> SdkResult<DeletedResponse> {
        self.transport.json(Call::delete(self.path(&["collections", name])?, options)).await
    }

    pub async fn get_storage(&self, options: Option<&RequestOptions>) -> SdkResult<DatabaseStorageStatus> {
        self.transport.json(Call::get(self.path(&["storage"])?, options)).await
    }

    pub async fn evict(&self, options: Option<&RequestOptions>) -> SdkResult<EvictDatabaseResponse> {
        self.transport.json(Call::post(self.path(&["evict"])?, options).long_running()).await
    }

    pub async fn hydrate(&self, options: Option<&RequestOptions>) -> SdkResult<HydrateDatabaseResponse> {
        self.transport.json(Call::post(self.path(&["hydrate"])?, options).long_running()).await
    }

    pub async fn create_backup(&self, label: Option<&str>, options: Option<&RequestOptions>) -> SdkResult<BackupInfo> {
        let body = match label {
            Some(label) => json!({ "label": label }),
            None => json!({}),
        };
        self.transport.json(Call::post(self.path(&["backups"])?, options).long_running().json(&body)?).await
    }

    pub async fn backup_list(&self, options: Option<&RequestOptions>) -> SdkResult<BackupList> {
        self.transport.json(Call::get(self.path(&["backups"])?, options)).await
    }

    pub async fn export_queues(&self, options: Option<&RequestOptions>) -> SdkResult<DownloadedObject> {
        let response = self.transport.stream(Call::get(self.path(&["export", "queues"])?, options).long_running()).await?;
        Ok(DownloadedObject::from_response("queues.ndjson".to_owned(), response))
    }

    pub async fn download_backup(&self, backup_id: &str, options: Option<&RequestOptions>) -> SdkResult<DownloadedBackup> {
        let response = self.transport.stream(Call::get(self.path(&["backups", backup_id, "download"])?, options).long_running()).await?;
        let object = DownloadedObject::from_response(backup_id.to_owned(), response);
        let sha256 = object.sha256.clone();
        let file_name = object.header("content-disposition").and_then(content_disposition_file_name);
        Ok(DownloadedBackup { backup_id: backup_id.to_owned(), sha256, file_name, object })
    }

    pub async fn restore_backup(&self, backup_id: &str, options: Option<&RequestOptions>) -> SdkResult<RestoreBackupResponse> {
        self.transport.json(Call::post(self.path(&["backups", backup_id, "restore"])?, options).long_running()).await
    }

    pub async fn delete_backup(&self, backup_id: &str, options: Option<&RequestOptions>) -> SdkResult<DeletedResponse> {
        self.transport.json(Call::delete(self.path(&["backups", backup_id])?, options)).await
    }

    pub fn begin_transaction(&self) -> TransactionBuilder {
        TransactionBuilder::bound(self.clone())
    }

    pub async fn run_transaction_without_documents(&self, request: &TransactionRequest, options: Option<&RequestOptions>) -> SdkResult<TransactionResponse> {
        #[derive(serde::Serialize)]
        #[serde(rename_all = "camelCase")]
        struct CompactTransaction<'a> {
            operations: &'a [crate::models::TransactionOperation],
            return_documents: bool,
        }
        let body = CompactTransaction { operations: &request.operations, return_documents: false };
        self.transport.json(Call::post(self.path(&["transactions"])?, options).json(&body)?).await
    }

    pub async fn run_transaction(&self, request: &TransactionRequest, options: Option<&RequestOptions>) -> SdkResult<TransactionResponse> {
        if request.operations.iter().any(|operation| operation.op == TransactionOpKind::Unknown) {
            return Err(SdkError::validation_error(
                "A transaction operation of the kind Unknown cannot be sent. A TransactionRequest cannot hold checks, versions or if_exists; run the builder with commit().",
            ));
        }
        self.transport.json(Call::post(self.path(&["transactions"])?, options).json(request)?).await
    }

    pub(crate) async fn run_encoded_transaction(&self, body: Vec<u8>, options: Option<&RequestOptions>) -> SdkResult<TransactionResponse> {
        self.transport.json(Call::post(self.path(&["transactions"])?, options).json_bytes(body)).await
    }
}
