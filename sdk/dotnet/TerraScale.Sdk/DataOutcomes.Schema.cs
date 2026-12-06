namespace TerraScale.Sdk;

public readonly union DropFieldOutcome(CollectionDefinition, ApiFailure) : ISdkOutcome<DropFieldOutcome>
{
    static DropFieldOutcome ISdkOutcome<DropFieldOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union DropRelationOutcome(CollectionDefinition, ApiFailure) : ISdkOutcome<DropRelationOutcome>
{
    static DropRelationOutcome ISdkOutcome<DropRelationOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ListIndexesOutcome(IReadOnlyList<IndexInfo>, ApiFailure) : ISdkOutcome<ListIndexesOutcome>
{
    static ListIndexesOutcome ISdkOutcome<ListIndexesOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union BulkWriteOutcome(BulkWriteResponse, ApiFailure) : ISdkOutcome<BulkWriteOutcome>
{
    static BulkWriteOutcome ISdkOutcome<BulkWriteOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union HydrateDatabaseOutcome(HydrateDatabaseResponse, ApiFailure) : ISdkOutcome<HydrateDatabaseOutcome>
{
    static HydrateDatabaseOutcome ISdkOutcome<HydrateDatabaseOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union SubscribeChangesOutcome(ChangeSubscription, ApiFailure) : ISdkOutcome<SubscribeChangesOutcome>
{
    static SubscribeChangesOutcome ISdkOutcome<SubscribeChangesOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union BulkInsertOutcome(BulkInsertResponse, ApiFailure) : ISdkOutcome<BulkInsertOutcome>
{
    static BulkInsertOutcome ISdkOutcome<BulkInsertOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ExportCollectionOutcome(DownloadedExport, ApiFailure) : ISdkOutcome<ExportCollectionOutcome>
{
    static ExportCollectionOutcome ISdkOutcome<ExportCollectionOutcome>.FromFailure(ApiFailure failure) => failure;
}
