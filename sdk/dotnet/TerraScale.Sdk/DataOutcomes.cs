namespace TerraScale.Sdk;

public readonly union ListCollectionsOutcome(IReadOnlyList<CollectionDefinition>, ApiFailure) : ISdkOutcome<ListCollectionsOutcome>
{
    static ListCollectionsOutcome ISdkOutcome<ListCollectionsOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union CreateCollectionOutcome(CollectionDefinition, ApiFailure) : ISdkOutcome<CreateCollectionOutcome>
{
    static CreateCollectionOutcome ISdkOutcome<CreateCollectionOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union GetCollectionOutcome(CollectionDefinition, ApiFailure) : ISdkOutcome<GetCollectionOutcome>
{
    static GetCollectionOutcome ISdkOutcome<GetCollectionOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union DropCollectionOutcome(DeletedResponse, ApiFailure) : ISdkOutcome<DropCollectionOutcome>
{
    static DropCollectionOutcome ISdkOutcome<DropCollectionOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union AddFieldOutcome(CollectionDefinition, ApiFailure) : ISdkOutcome<AddFieldOutcome>
{
    static AddFieldOutcome ISdkOutcome<AddFieldOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union AddRelationOutcome(CollectionDefinition, ApiFailure) : ISdkOutcome<AddRelationOutcome>
{
    static AddRelationOutcome ISdkOutcome<AddRelationOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union CreateIndexOutcome(CollectionDefinition, ApiFailure) : ISdkOutcome<CreateIndexOutcome>
{
    static CreateIndexOutcome ISdkOutcome<CreateIndexOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union DropIndexOutcome(DeletedResponse, ApiFailure) : ISdkOutcome<DropIndexOutcome>
{
    static DropIndexOutcome ISdkOutcome<DropIndexOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union InsertDocumentOutcome(StoredDocument, ApiFailure) : ISdkOutcome<InsertDocumentOutcome>
{
    static InsertDocumentOutcome ISdkOutcome<InsertDocumentOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union GetDocumentOutcome(StoredDocument, ApiFailure) : ISdkOutcome<GetDocumentOutcome>
{
    static GetDocumentOutcome ISdkOutcome<GetDocumentOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union UpdateDocumentOutcome(StoredDocument, ApiFailure) : ISdkOutcome<UpdateDocumentOutcome>
{
    static UpdateDocumentOutcome ISdkOutcome<UpdateDocumentOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union UpsertDocumentOutcome(StoredDocument, ApiFailure) : ISdkOutcome<UpsertDocumentOutcome>
{
    static UpsertDocumentOutcome ISdkOutcome<UpsertDocumentOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union DeleteDocumentOutcome(DeletedResponse, ApiFailure) : ISdkOutcome<DeleteDocumentOutcome>
{
    static DeleteDocumentOutcome ISdkOutcome<DeleteDocumentOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union QueryDocumentsOutcome(QueryResponse, ApiFailure) : ISdkOutcome<QueryDocumentsOutcome>
{
    static QueryDocumentsOutcome ISdkOutcome<QueryDocumentsOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union SearchDocumentsOutcome(QueryResponse, ApiFailure) : ISdkOutcome<SearchDocumentsOutcome>
{
    static SearchDocumentsOutcome ISdkOutcome<SearchDocumentsOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union AggregateDocumentsOutcome(AggregateResponse, ApiFailure) : ISdkOutcome<AggregateDocumentsOutcome>
{
    static AggregateDocumentsOutcome ISdkOutcome<AggregateDocumentsOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union CommitTransactionOutcome(TransactionResponse, ApiFailure) : ISdkOutcome<CommitTransactionOutcome>
{
    static CommitTransactionOutcome ISdkOutcome<CommitTransactionOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union InsertTypedDocumentOutcome<T>(TypedDocument<T>, ApiFailure) : ISdkOutcome<InsertTypedDocumentOutcome<T>>
{
    static InsertTypedDocumentOutcome<T> ISdkOutcome<InsertTypedDocumentOutcome<T>>.FromFailure(ApiFailure failure) => failure;
}

public readonly union GetTypedDocumentOutcome<T>(TypedDocument<T>, ApiFailure) : ISdkOutcome<GetTypedDocumentOutcome<T>>
{
    static GetTypedDocumentOutcome<T> ISdkOutcome<GetTypedDocumentOutcome<T>>.FromFailure(ApiFailure failure) => failure;
}

public readonly union UpdateTypedDocumentOutcome<T>(TypedDocument<T>, ApiFailure) : ISdkOutcome<UpdateTypedDocumentOutcome<T>>
{
    static UpdateTypedDocumentOutcome<T> ISdkOutcome<UpdateTypedDocumentOutcome<T>>.FromFailure(ApiFailure failure) => failure;
}

public readonly union UpsertTypedDocumentOutcome<T>(TypedDocument<T>, ApiFailure) : ISdkOutcome<UpsertTypedDocumentOutcome<T>>
{
    static UpsertTypedDocumentOutcome<T> ISdkOutcome<UpsertTypedDocumentOutcome<T>>.FromFailure(ApiFailure failure) => failure;
}

public readonly union QueryTypedDocumentsOutcome<T>(TypedQueryPage<T>, ApiFailure) : ISdkOutcome<QueryTypedDocumentsOutcome<T>>
{
    static QueryTypedDocumentsOutcome<T> ISdkOutcome<QueryTypedDocumentsOutcome<T>>.FromFailure(ApiFailure failure) => failure;
}

public readonly union SearchTypedDocumentsOutcome<T>(TypedQueryPage<T>, ApiFailure) : ISdkOutcome<SearchTypedDocumentsOutcome<T>>
{
    static SearchTypedDocumentsOutcome<T> ISdkOutcome<SearchTypedDocumentsOutcome<T>>.FromFailure(ApiFailure failure) => failure;
}

public readonly union SubscribeCollectionOutcome(CollectionSubscription, ApiFailure) : ISdkOutcome<SubscribeCollectionOutcome>
{
    static SubscribeCollectionOutcome ISdkOutcome<SubscribeCollectionOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union SubscribeTypedCollectionOutcome<T>(CollectionSubscription<T>, ApiFailure) : ISdkOutcome<SubscribeTypedCollectionOutcome<T>>
{
    static SubscribeTypedCollectionOutcome<T> ISdkOutcome<SubscribeTypedCollectionOutcome<T>>.FromFailure(ApiFailure failure) => failure;
}

public readonly union GetDatabaseStorageOutcome(DatabaseStorageStatus, ApiFailure) : ISdkOutcome<GetDatabaseStorageOutcome>
{
    static GetDatabaseStorageOutcome ISdkOutcome<GetDatabaseStorageOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union EvictDatabaseOutcome(EvictDatabaseResponse, ApiFailure) : ISdkOutcome<EvictDatabaseOutcome>
{
    static EvictDatabaseOutcome ISdkOutcome<EvictDatabaseOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union CreateBackupOutcome(BackupInfo, ApiFailure) : ISdkOutcome<CreateBackupOutcome>
{
    static CreateBackupOutcome ISdkOutcome<CreateBackupOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ListBackupsOutcome(IReadOnlyList<BackupInfo>, ApiFailure) : ISdkOutcome<ListBackupsOutcome>
{
    static ListBackupsOutcome ISdkOutcome<ListBackupsOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union GetBackupListOutcome(BackupList, ApiFailure) : ISdkOutcome<GetBackupListOutcome>
{
    static GetBackupListOutcome ISdkOutcome<GetBackupListOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union DownloadBackupOutcome(DownloadedBackup, ApiFailure) : ISdkOutcome<DownloadBackupOutcome>
{
    static DownloadBackupOutcome ISdkOutcome<DownloadBackupOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union RestoreBackupOutcome(RestoreBackupResponse, ApiFailure) : ISdkOutcome<RestoreBackupOutcome>
{
    static RestoreBackupOutcome ISdkOutcome<RestoreBackupOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union DeleteBackupOutcome(BackupDeletedResponse, ApiFailure) : ISdkOutcome<DeleteBackupOutcome>
{
    static DeleteBackupOutcome ISdkOutcome<DeleteBackupOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union CountDocumentsOutcome(long, ApiFailure) : ISdkOutcome<CountDocumentsOutcome>
{
    static CountDocumentsOutcome ISdkOutcome<CountDocumentsOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union FirstDocumentOutcome(StoredDocument, NoDocumentFound, ApiFailure);

public readonly union FirstTypedDocumentOutcome<T>(TypedDocument<T>, NoDocumentFound, ApiFailure);
