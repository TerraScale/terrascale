using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TerraScale.Sdk;

public sealed partial class CollectionClient
{
    public const int MaxBulkInsertDocuments = 250;

    internal const string NdjsonMediaType = "application/x-ndjson";

    internal const string JsonMediaType = "application/json";

    public Task<ExportCollectionOutcome> ExportStreamAsync(CollectionExportOptions? options = null, CancellationToken cancellationToken = default)
    {
        var format = options?.Format ?? CollectionExportFormat.Ndjson;
        return Transport.SendStreamAsync<ExportCollectionOutcome>(
            HttpMethod.Get,
            ExportPath(options),
            format == CollectionExportFormat.Json ? JsonMediaType : NdjsonMediaType,
            [],
            (response, stream) => new DownloadedExport(response, stream, Name, format),
            cancellationToken);
    }

    public Task<BulkInsertOutcome> BulkInsertAsync(IReadOnlyList<JsonElement> documents, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(documents);
        ArgumentOutOfRangeException.ThrowIfZero(documents.Count, nameof(documents));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(documents.Count, MaxBulkInsertDocuments, nameof(documents));
        return Transport.SendBodyAsync<BulkInsertRequest, BulkInsertResponse, BulkInsertOutcome>(
            HttpMethod.Post,
            $"{Path}/bulk/insert",
            new BulkInsertRequest(documents),
            SdkWireJsonContext.Default.BulkInsertRequest,
            SdkWireJsonContext.Default.BulkInsertResponse,
            static body => body,
            cancellationToken);
    }

    public Task<BulkInsertOutcome> BulkInsertAsync(IReadOnlyList<JsonObject> documents, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(documents);
        var elements = new JsonElement[documents.Count];
        for (var i = 0; i < documents.Count; i++)
        {
            elements[i] = ToElement(documents[i]);
        }
        return BulkInsertAsync(elements, cancellationToken);
    }

    internal string ExportPath(CollectionExportOptions? options)
    {
        if (options is null)
        {
            return $"{Path}/export";
        }
        if (options.Limit is { } limit)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit, nameof(options));
            ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, CollectionExportOptions.MaxLimit, nameof(options));
        }
        return SdkPath.WithQuery(
            $"{Path}/export",
            ("format", options.Format == CollectionExportFormat.Json ? "json" : "ndjson"),
            ("where", options.Where is { } where ? JsonSerializer.Serialize(where, SdkWireJsonContext.Default.FilterNode) : null),
            ("sort", SortQuery(options.Sort)),
            ("select", NameList(options.Select)),
            ("limit", options.Limit?.ToString(CultureInfo.InvariantCulture)));
    }
}
