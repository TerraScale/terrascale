namespace TerraScale;

public readonly union ListCollectionsOutcome(IReadOnlyList<CollectionDefinition>, ApiFailure) : ISdkOutcome<ListCollectionsOutcome>
{
    static ListCollectionsOutcome ISdkOutcome<ListCollectionsOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union CreateCollectionOutcome(CollectionDefinition, ApiFailure) : ISdkOutcome<CreateCollectionOutcome>
{
    static CreateCollectionOutcome ISdkOutcome<CreateCollectionOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union CreateCollectionsOutcome(CreatedCollections, ApiFailure) : ISdkOutcome<CreateCollectionsOutcome>
{
    static CreateCollectionsOutcome ISdkOutcome<CreateCollectionsOutcome>.FromFailure(ApiFailure failure) => failure;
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

public readonly union SetCollectionDescriptionOutcome(CollectionDefinition, ApiFailure) : ISdkOutcome<SetCollectionDescriptionOutcome>
{
    static SetCollectionDescriptionOutcome ISdkOutcome<SetCollectionDescriptionOutcome>.FromFailure(ApiFailure failure) => failure;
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

public readonly union SearchIdsOutcome(SearchHits, ApiFailure) : ISdkOutcome<SearchIdsOutcome>
{
    static SearchIdsOutcome ISdkOutcome<SearchIdsOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union AggregateDocumentsOutcome(AggregateResponse, ApiFailure) : ISdkOutcome<AggregateDocumentsOutcome>
{
    static AggregateDocumentsOutcome ISdkOutcome<AggregateDocumentsOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union VectorSearchOutcome(VectorSearchResponse, ApiFailure) : ISdkOutcome<VectorSearchOutcome>
{
    static VectorSearchOutcome ISdkOutcome<VectorSearchOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union CommitTransactionOutcome(TransactionResponse, ApiFailure) : ISdkOutcome<CommitTransactionOutcome>
{
    static CommitTransactionOutcome ISdkOutcome<CommitTransactionOutcome>.FromFailure(ApiFailure failure) => failure;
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
