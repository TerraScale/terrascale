using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale.Sdk;

public sealed partial class CollectionClient<T>
{
    internal JsonTypeInfo<T> TypeInfo => _typeInfo;

    public Task<QueryTypedDocumentsOutcome<T>> ListAsync(
        ListDocumentsOptions? options = null,
        CancellationToken cancellationToken = default) =>
        Transport.GetAsync<QueryResponse, QueryTypedDocumentsOutcome<T>>(
            Untyped.ListPath(options),
            response => ReadPage<QueryTypedDocumentsOutcome<T>>(response, static page => page),
            cancellationToken);

    public Task<CountDocumentsOutcome> CountAsync(FilterNode? where = null, CancellationToken cancellationToken = default) =>
        Untyped.CountAsync(where, cancellationToken);

    public Task<GetTypedDocumentOutcome<T>> GetAsync(
        string id,
        GetDocumentOptions options,
        CancellationToken cancellationToken = default) =>
        Transport.GetAsync<StoredDocument, GetTypedDocumentOutcome<T>>(
            Untyped.DocumentPath(id, options),
            stored => ReadDocument<GetTypedDocumentOutcome<T>>(stored, static typed => typed),
            cancellationToken);

    public DocumentSearch<T> Search(string query) => new(this, query);

    public Task<SearchTypedDocumentsOutcome<T>> SearchAsync(SearchRequest request, CancellationToken cancellationToken = default) =>
        Transport.SendJsonAsync<QueryResponse, SearchTypedDocumentsOutcome<T>>(
            HttpMethod.Post,
            Untyped.SearchPath,
            CollectionClient.SearchContent(request),
            SdkJson.TypeInfo<QueryResponse>(),
            response => ReadPage<SearchTypedDocumentsOutcome<T>>(response, static page => page),
            cancellationToken);

    internal TypedDocument<T>? TryConvert(StoredDocument document, out string? error)
    {
        TypedDocument<T>? typed;
        try
        {
            typed = ToTyped(document);
        }
        catch (JsonException ex)
        {
            error = $"Document '{document.Id}' does not match {typeof(T).Name}: {ex.Message}";
            return null;
        }
        catch (NotSupportedException ex)
        {
            error = $"Document '{document.Id}' could not be converted to {typeof(T).Name}: {ex.Message}";
            return null;
        }
        error = typed is null ? $"Document '{document.Id}' deserialized to null." : null;
        return typed;
    }
}
