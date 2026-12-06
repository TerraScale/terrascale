namespace TerraScale.Sdk;

public sealed partial class DatabaseClient
{
    public Task<GetDatabaseOutcome> GetDetailsAsync(CancellationToken cancellationToken = default) =>
        Transport.GetAsync<DatabaseDetails, GetDatabaseOutcome>(
            Path,
            SdkWireJsonContext.Default.DatabaseDetails,
            static body => body,
            cancellationToken);

    public Task<HydrateDatabaseOutcome> HydrateAsync(CancellationToken cancellationToken = default) =>
        Transport.PostEmptyAsync<HydrateDatabaseResponse, HydrateDatabaseOutcome>(
            $"{Path}/hydrate",
            SdkWireJsonContext.Default.HydrateDatabaseResponse,
            static body => body,
            cancellationToken);

    public Task<DropFieldOutcome> DropFieldAsync(string collection, string field, CancellationToken cancellationToken = default) =>
        Transport.DeleteAsync<CollectionDefinition, DropFieldOutcome>(
            $"{CollectionPath(collection)}/fields/{SdkPath.Segment(field)}",
            SdkWireJsonContext.Default.CollectionDefinition,
            static body => body,
            cancellationToken);

    public Task<DropRelationOutcome> DropRelationAsync(string collection, string relation, CancellationToken cancellationToken = default) =>
        Transport.DeleteAsync<CollectionDefinition, DropRelationOutcome>(
            $"{CollectionPath(collection)}/relations/{SdkPath.Segment(relation)}",
            SdkWireJsonContext.Default.CollectionDefinition,
            static body => body,
            cancellationToken);

    public Task<ListIndexesOutcome> ListIndexesAsync(string collection, CancellationToken cancellationToken = default) =>
        Transport.GetAsync<ItemsResponse<IndexInfo>, ListIndexesOutcome>(
            $"{CollectionPath(collection)}/indexes",
            SdkWireJsonContext.Default.ItemsResponseIndexInfo,
            static body => body.Items,
            cancellationToken);

    public Task<BulkWriteOutcome> BulkUpdateAsync(string collection, BulkUpdateRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Transport.SendBodyAsync<BulkUpdateRequest, BulkWriteResponse, BulkWriteOutcome>(
            HttpMethod.Post,
            $"{CollectionPath(collection)}/bulk/update",
            request,
            SdkWireJsonContext.Default.BulkUpdateRequest,
            SdkWireJsonContext.Default.BulkWriteResponse,
            static body => body,
            cancellationToken);
    }

    public Task<BulkWriteOutcome> BulkDeleteAsync(string collection, BulkDeleteRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Transport.SendBodyAsync<BulkDeleteRequest, BulkWriteResponse, BulkWriteOutcome>(
            HttpMethod.Post,
            $"{CollectionPath(collection)}/bulk/delete",
            request,
            SdkWireJsonContext.Default.BulkDeleteRequest,
            SdkWireJsonContext.Default.BulkWriteResponse,
            static body => body,
            cancellationToken);
    }

    public Task<SubscribeChangesOutcome> SubscribeAsync(SubscribeOptions? options = null, CancellationToken cancellationToken = default) =>
        ChangeSubscription.SubscribeAsync(
            Transport,
            new ChangeStreamScope($"{Path}/events", ProjectId, Name, null, Resumable: true),
            options,
            cancellationToken);
}
