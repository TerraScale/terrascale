using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TerraScale.Sdk;

public sealed partial class CollectionClient
{
    public Task<UpdateDocumentOutcome> UpdateAsync(
        string id,
        JsonElement changes,
        UpdateOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        return SendConditionalPatchAsync(id, SdkDynamicWriter.PatchContent(changes, options.Unset), options, cancellationToken);
    }

    public Task<UpdateDocumentOutcome> UpdateAsync(
        string id,
        JsonObject changes,
        UpdateOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        return SendConditionalPatchAsync(id, SdkDynamicWriter.PatchContent(changes, options.Unset), options, cancellationToken);
    }

    public Task<UpdateDocumentOutcome> UpdateAsync(
        string id,
        IReadOnlyDictionary<string, object?> changes,
        UpdateOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        return SendConditionalPatchAsync(id, SdkDynamicWriter.PatchContent(changes, options.Unset), options, cancellationToken);
    }

    public Task<UpdateDocumentOutcome> UnsetFieldsAsync(
        string id,
        IReadOnlyList<string> fields,
        DateTimeOffset? expectedUpdatedAt = null,
        CancellationToken cancellationToken = default) =>
        UpdateAsync(id, new JsonObject(), new UpdateOptions { Unset = fields, ExpectedUpdatedAt = expectedUpdatedAt }, cancellationToken);

    public Task<UpsertDocumentOutcome> UpsertAsync(
        string id,
        JsonElement document,
        DateTimeOffset expectedUpdatedAt,
        CancellationToken cancellationToken = default) =>
        SendDocumentAsync<UpsertDocumentOutcome>(
            HttpMethod.Put,
            ConditionalDocumentPath(id, expectedUpdatedAt),
            ElementContent(document),
            static body => body,
            cancellationToken);

    public Task<UpsertDocumentOutcome> UpsertAsync(
        string id,
        JsonObject document,
        DateTimeOffset expectedUpdatedAt,
        CancellationToken cancellationToken = default) =>
        SendDocumentAsync<UpsertDocumentOutcome>(
            HttpMethod.Put,
            ConditionalDocumentPath(id, expectedUpdatedAt),
            ObjectContent(document),
            static body => body,
            cancellationToken);

    public Task<UpsertDocumentOutcome> UpsertAsync(
        string id,
        IReadOnlyDictionary<string, object?> document,
        DateTimeOffset expectedUpdatedAt,
        CancellationToken cancellationToken = default) =>
        SendDocumentAsync<UpsertDocumentOutcome>(
            HttpMethod.Put,
            ConditionalDocumentPath(id, expectedUpdatedAt),
            SdkDynamicWriter.Content(document),
            static body => body,
            cancellationToken);

    public Task<DeleteDocumentOutcome> DeleteAsync(string id, DateTimeOffset expectedUpdatedAt, CancellationToken cancellationToken = default) =>
        Transport.DeleteAsync<DeletedResponse, DeleteDocumentOutcome>(
            ConditionalDocumentPath(id, expectedUpdatedAt),
            SdkWireJsonContext.Default.DeletedResponse,
            static body => body,
            cancellationToken);

    public Task<DropFieldOutcome> DropFieldAsync(string field, CancellationToken cancellationToken = default) =>
        Database.DropFieldAsync(Name, field, cancellationToken);

    public Task<DropRelationOutcome> DropRelationAsync(string relation, CancellationToken cancellationToken = default) =>
        Database.DropRelationAsync(Name, relation, cancellationToken);

    public Task<ListIndexesOutcome> ListIndexesAsync(CancellationToken cancellationToken = default) =>
        Database.ListIndexesAsync(Name, cancellationToken);

    public Task<BulkWriteOutcome> BulkUpdateAsync(FilterNode where, JsonElement set, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(where);
        return Database.BulkUpdateAsync(Name, new BulkUpdateRequest(where, set), cancellationToken);
    }

    public Task<BulkWriteOutcome> BulkUpdateAsync(FilterNode where, JsonObject set, CancellationToken cancellationToken = default) =>
        BulkUpdateAsync(where, ToElement(set), cancellationToken);

    public Task<BulkWriteOutcome> BulkUpdateAsync(
        FilterNode where,
        IReadOnlyDictionary<string, object?> set,
        CancellationToken cancellationToken = default) =>
        BulkUpdateAsync(where, ToElement(set), cancellationToken);

    public Task<BulkInsertOutcome> BulkInsertAsync(
        IReadOnlyList<IReadOnlyDictionary<string, object?>> documents,
        CancellationToken cancellationToken = default) =>
        BulkInsertContent.CountFailure(documents) is { } invalid
            ? Task.FromResult<BulkInsertOutcome>(invalid)
            : SendBulkInsertAsync(BulkInsertContent.Dictionaries(documents), cancellationToken);

    public Task<BulkWriteOutcome> BulkDeleteAsync(FilterNode where, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(where);
        return Database.BulkDeleteAsync(Name, new BulkDeleteRequest(where), cancellationToken);
    }

    internal string BulkInsertPath => $"{Path}/bulk/insert";

    private Task<BulkInsertOutcome> SendBulkInsertAsync(HttpContent content, CancellationToken cancellationToken) =>
        Transport.SendJsonAsync<BulkInsertResponse, BulkInsertOutcome>(
            HttpMethod.Post,
            BulkInsertPath,
            content,
            SdkWireJsonContext.Default.BulkInsertResponse,
            static body => body,
            cancellationToken);

    internal string ConditionalDocumentPath(string id, DateTimeOffset? expectedUpdatedAt) =>
        SdkPath.WithQuery(
            DocumentPath(id),
            (DocumentPatch.ExpectedUpdatedAtQuery, expectedUpdatedAt?.ToString("O", CultureInfo.InvariantCulture)));

    private Task<UpdateDocumentOutcome> SendConditionalPatchAsync(
        string id,
        PatchContentOutcome patch,
        UpdateOptions options,
        CancellationToken cancellationToken) =>
        patch switch
        {
            HttpContent content => SendDocumentAsync<UpdateDocumentOutcome>(
                HttpMethod.Patch,
                ConditionalDocumentPath(id, options.ExpectedUpdatedAt),
                content,
                static body => body,
                cancellationToken),
            ApiFailure failure => Task.FromResult<UpdateDocumentOutcome>(failure),
        };
}
