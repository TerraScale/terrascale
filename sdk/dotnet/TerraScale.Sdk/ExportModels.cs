using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace TerraScale.Sdk;

public enum CollectionExportFormat
{
    Ndjson,
    Json,
}

public sealed record CollectionExportOptions
{
    public const int DefaultLimit = 10_000;

    public const int MaxLimit = 50_000;

    public CollectionExportFormat Format { get; init; } = CollectionExportFormat.Ndjson;

    public FilterNode? Where { get; init; }

    public IReadOnlyList<SortSpec>? Sort { get; init; }

    public IReadOnlyList<string>? Select { get; init; }

    public int? Limit { get; init; }
}

public sealed record BulkInsertRequest(IReadOnlyList<JsonElement> Documents);

public sealed record BulkInsertResponse(IReadOnlyList<StoredDocument> Items, int Count);

public sealed class DownloadedExport : DownloadedContent
{
    internal DownloadedExport(HttpResponseMessage response, Stream content, string collection, CollectionExportFormat format)
        : base(response, content)
    {
        Collection = collection;
        Format = format;
    }

    public string Collection { get; }

    public CollectionExportFormat Format { get; }

    public async Task<string> ReadAllTextAsync(CancellationToken cancellationToken = default)
    {
        using var reader = new StreamReader(Content, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
    }

    public IAsyncEnumerable<StoredDocument> ReadDocumentsAsync(CancellationToken cancellationToken = default) =>
        Format == CollectionExportFormat.Json ? ReadArrayAsync(cancellationToken) : ReadLinesAsync(cancellationToken);

    private async IAsyncEnumerable<StoredDocument> ReadArrayAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var document in JsonSerializer.DeserializeAsyncEnumerable(Content, SdkWireJsonContext.Default.StoredDocument, cancellationToken).ConfigureAwait(false))
        {
            if (document is not null)
            {
                yield return document;
            }
        }
    }

    private async IAsyncEnumerable<StoredDocument> ReadLinesAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(Content, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (line.Length > 0 && JsonSerializer.Deserialize(line, SdkWireJsonContext.Default.StoredDocument) is { } document)
            {
                yield return document;
            }
        }
    }
}
