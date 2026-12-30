using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale;

public sealed partial class CollectionClient<T>
{
    internal JsonTypeInfo<T> TypeInfo => _typeInfo;

    public Task<QueryTypedDocumentsOutcome<T>> ListAsync(
        ListDocumentsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (CanonicalQuery.TryBuildListGetPath(Untyped.DocumentsPath, options) is { } getPath)
        {
            return SendPageAsync<QueryTypedDocumentsOutcome<T>>(
                HttpMethod.Get,
                getPath,
                null,
                static page => page,
                cancellationToken);
        }
        return QueryAsync(CanonicalQuery.ToQueryRequest(options!), cancellationToken);
    }

    public Task<ExportCollectionOutcome> ExportStreamAsync(
        CollectionExportOptions? options = null,
        CancellationToken cancellationToken = default) =>
        Untyped.ExportStreamAsync(options, cancellationToken);

    public Task<CountDocumentsOutcome> CountAsync(FilterNode? where = null, CancellationToken cancellationToken = default) =>
        Untyped.CountAsync(where, cancellationToken);

    public Task<GetTypedDocumentOutcome<T>> GetAsync(
        string id,
        GetDocumentOptions options,
        CancellationToken cancellationToken = default) =>
        SendDocumentAsync<GetTypedDocumentOutcome<T>>(
            HttpMethod.Get,
            Untyped.DocumentPath(id, options),
            null,
            static typed => typed,
            cancellationToken);

    public DocumentSearch<T> Search(string query) => new(this, query);

    public Task<SearchTypedDocumentsOutcome<T>> SearchAsync(SearchRequest request, CancellationToken cancellationToken = default)
    {
        if (CanonicalQuery.TryBuildSearchGetPath(Untyped.SearchPath, request) is { } getPath)
        {
            return SendPageAsync<SearchTypedDocumentsOutcome<T>>(
                HttpMethod.Get,
                getPath,
                null,
                static page => page,
                cancellationToken);
        }
        return SendPageAsync<SearchTypedDocumentsOutcome<T>>(
            HttpMethod.Post,
            Untyped.SearchPath,
            CollectionClient.SearchContent(request),
            static page => page,
            cancellationToken);
    }

    public Task<SearchIdsOutcome> SearchIdsAsync(SearchRequest request, CancellationToken cancellationToken = default) =>
        Untyped.SearchIdsAsync(request, cancellationToken);

    internal TypedDocument<T>? TryConvert(StoredDocument document, out string? error)
    {
        ArgumentNullException.ThrowIfNull(document);
        T? value;
        try
        {
            value = TypedDocumentReader.ConvertData(document.Data, _typeInfo, Codec);
        }
        catch (JsonException ex)
        {
            error = $"Document '{document.Id}' does not match {typeof(T).Name}: {ex.Message}";
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            error = $"Document '{document.Id}' could not be converted to {typeof(T).Name}: {ex.GetType().Name}: {ex.Message}";
            return null;
        }
        if (value is null)
        {
            error = $"Document '{document.Id}' deserialized to null.";
            return null;
        }
        error = null;
        return new TypedDocument<T>(document.Id, document.CreatedAt, document.UpdatedAt, value, document.Data) { Score = document.Score };
    }
}
