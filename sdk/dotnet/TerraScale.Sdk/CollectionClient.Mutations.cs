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
        var patch = ApplyUnset(changes, options.Unset);
        return patch switch
        {
            JsonElement body => Transport.SendJsonAsync<StoredDocument, UpdateDocumentOutcome>(
                HttpMethod.Patch,
                ConditionalDocumentPath(id, options.ExpectedUpdatedAt),
                ElementContent(body),
                SdkJson.TypeInfo<StoredDocument>(),
                static stored => stored,
                cancellationToken),
            ApiFailure failure => Task.FromResult<UpdateDocumentOutcome>(failure),
        };
    }

    public Task<UpdateDocumentOutcome> UpdateAsync(
        string id,
        JsonObject changes,
        UpdateOptions options,
        CancellationToken cancellationToken = default) =>
        UpdateAsync(id, ToElement(changes), options, cancellationToken);

    public Task<UpdateDocumentOutcome> UpdateAsync(
        string id,
        IReadOnlyDictionary<string, object?> changes,
        UpdateOptions options,
        CancellationToken cancellationToken = default) =>
        UpdateAsync(id, ToElement(changes), options, cancellationToken);

    public Task<UpdateDocumentOutcome> UnsetFieldsAsync(
        string id,
        IReadOnlyList<string> fields,
        DateTimeOffset? expectedUpdatedAt = null,
        CancellationToken cancellationToken = default) =>
        UpdateAsync(id, new JsonObject(), new UpdateOptions { Unset = fields, ExpectedUpdatedAt = expectedUpdatedAt }, cancellationToken);

    public Task<DeleteDocumentOutcome> DeleteAsync(string id, DateTimeOffset expectedUpdatedAt, CancellationToken cancellationToken = default) =>
        Transport.DeleteAsync<DeletedResponse, DeleteDocumentOutcome>(
            ConditionalDocumentPath(id, expectedUpdatedAt),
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

    public Task<BulkWriteOutcome> BulkDeleteAsync(FilterNode where, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(where);
        return Database.BulkDeleteAsync(Name, new BulkDeleteRequest(where), cancellationToken);
    }

    internal string ConditionalDocumentPath(string id, DateTimeOffset? expectedUpdatedAt) =>
        SdkPath.WithQuery(
            DocumentPath(id),
            (DocumentPatch.ExpectedUpdatedAtQuery, expectedUpdatedAt?.ToString("O", CultureInfo.InvariantCulture)));

    internal static PatchBodyOutcome ApplyUnset(JsonElement changes, IReadOnlyList<string>? unset)
    {
        if (unset is not { Count: > 0 })
        {
            return changes;
        }
        if (changes.ValueKind != JsonValueKind.Object || JsonNode.Parse(changes.GetRawText()) is not JsonObject patch)
        {
            return (ApiFailure)new ValidationFailed(ApiErrorCodes.ValidationError, "Unset requires the patch body to be a JSON object.");
        }
        if (patch[DocumentPatch.UnsetKey] is not JsonArray fields)
        {
            fields = [];
            patch[DocumentPatch.UnsetKey] = fields;
        }
        foreach (var field in unset)
        {
            if (field is not { Length: > 0 })
            {
                return (ApiFailure)new ValidationFailed(ApiErrorCodes.ValidationError, "Unset field names must be non-empty.");
            }
            fields.Add(field);
        }
        return ToElement(patch);
    }
}

internal readonly union PatchBodyOutcome(JsonElement, ApiFailure);
