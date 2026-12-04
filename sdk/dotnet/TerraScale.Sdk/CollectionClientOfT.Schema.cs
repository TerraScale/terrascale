using System.Text.Json;
using System.Text.Json.Nodes;

namespace TerraScale.Sdk;

public sealed partial class CollectionClient<T>
{
    public Task<CreateCollectionOutcome> CreateCollectionAsync(CollectionMode mode, CancellationToken cancellationToken = default) =>
        Untyped.CreateCollectionAsync(mode, cancellationToken);

    public Task<AddRelationOutcome> AddRelationAsync(
        string name,
        string targetCollection,
        string localField,
        string targetField = "id",
        bool many = false,
        CancellationToken cancellationToken = default) =>
        Untyped.AddRelationAsync(name, targetCollection, localField, targetField, many, cancellationToken);

    public Task<DropFieldOutcome> DropFieldAsync(string field, CancellationToken cancellationToken = default) =>
        Untyped.DropFieldAsync(field, cancellationToken);

    public Task<DropRelationOutcome> DropRelationAsync(string relation, CancellationToken cancellationToken = default) =>
        Untyped.DropRelationAsync(relation, cancellationToken);

    public Task<ListIndexesOutcome> ListIndexesAsync(CancellationToken cancellationToken = default) =>
        Untyped.ListIndexesAsync(cancellationToken);

    public Task<BulkWriteOutcome> BulkUpdateAsync(FilterNode where, JsonElement set, CancellationToken cancellationToken = default) =>
        Untyped.BulkUpdateAsync(where, set, cancellationToken);

    public Task<BulkWriteOutcome> BulkUpdateAsync(FilterNode where, JsonObject set, CancellationToken cancellationToken = default) =>
        Untyped.BulkUpdateAsync(where, set, cancellationToken);

    public Task<BulkWriteOutcome> BulkUpdateAsync(
        FilterNode where,
        IReadOnlyDictionary<string, object?> set,
        CancellationToken cancellationToken = default) =>
        Untyped.BulkUpdateAsync(where, set, cancellationToken);

    public Task<BulkWriteOutcome> BulkDeleteAsync(FilterNode where, CancellationToken cancellationToken = default) =>
        Untyped.BulkDeleteAsync(where, cancellationToken);

    public Task<UpdateTypedDocumentOutcome<T>> UpdateAsync(
        string id,
        T document,
        UpdateOptions options,
        CancellationToken cancellationToken = default) =>
        SendConditionalPatchAsync(id, JsonSerializer.SerializeToElement(document, _typeInfo), options, cancellationToken);

    public Task<UpdateTypedDocumentOutcome<T>> UpdateAsync(
        string id,
        JsonObject changes,
        UpdateOptions options,
        CancellationToken cancellationToken = default) =>
        SendConditionalPatchAsync(id, CollectionClient.ToElement(changes), options, cancellationToken);

    public Task<UpdateTypedDocumentOutcome<T>> UpdateAsync(
        string id,
        IReadOnlyDictionary<string, object?> changes,
        UpdateOptions options,
        CancellationToken cancellationToken = default) =>
        SendConditionalPatchAsync(id, CollectionClient.ToElement(changes), options, cancellationToken);

    public Task<DeleteDocumentOutcome> DeleteAsync(string id, DateTimeOffset expectedUpdatedAt, CancellationToken cancellationToken = default) =>
        Untyped.DeleteAsync(id, expectedUpdatedAt, cancellationToken);

    private Task<UpdateTypedDocumentOutcome<T>> SendConditionalPatchAsync(
        string id,
        JsonElement changes,
        UpdateOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        return CollectionClient.ApplyUnset(changes, options.Unset) switch
        {
            JsonElement body => SendPatchAsync(
                Untyped.ConditionalDocumentPath(id, options.ExpectedUpdatedAt),
                CollectionClient.ElementContent(body),
                cancellationToken),
            ApiFailure failure => Task.FromResult<UpdateTypedDocumentOutcome<T>>(failure),
        };
    }
}
