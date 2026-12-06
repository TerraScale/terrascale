using System.Buffers;
using System.IO.Pipelines;
using System.Text.Json;
using Microsoft.Net.Http.Headers;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed record CollectionExportFormat(string Name, string MediaType, bool LineDelimited)
{
    public const string NdjsonContentType = "application/x-ndjson";

    public const string JsonContentType = "application/json";

    public static readonly CollectionExportFormat Ndjson = new("ndjson", NdjsonContentType, true);

    public static readonly CollectionExportFormat Json = new("json", JsonContentType, false);

    public string ContentType => MediaType + "; charset=utf-8";

    public static CollectionExportFormat? Parse(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        null or "" or "ndjson" => Ndjson,
        "json" => Json,
        _ => null,
    };
}

public sealed partial class CollectionExportResult(
    DocumentEngine engine,
    string dbKey,
    string collection,
    ExportPlan plan,
    QueryResponse first) : IResult
{
    public async Task ExecuteAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        var response = httpContext.Response;
        var cancellationToken = httpContext.RequestAborted;
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = plan.Format.ContentType;
        response.Headers.CacheControl = "no-store";
        response.Headers[HeaderNames.XContentTypeOptions] = "nosniff";
        var disposition = new ContentDispositionHeaderValue("attachment");
        disposition.SetHttpFileName($"{collection}.{plan.Format.Name}");
        response.Headers.ContentDisposition = disposition.ToString();

        var pipe = response.BodyWriter;
        await using var writer = new Utf8JsonWriter(pipe, new JsonWriterOptions());
        if (!plan.Format.LineDelimited)
        {
            writer.WriteStartArray();
        }

        var failure = await WritePagesAsync(writer, pipe, cancellationToken);
        if (failure is { } detail)
        {
            var logger = httpContext.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("TerraScale.Server.Export");
            if (logger is not null)
            {
                LogExportAborted(logger, collection, httpContext.TraceIdentifier, detail);
            }

            httpContext.Abort();
            return;
        }

        if (!plan.Format.LineDelimited)
        {
            writer.WriteEndArray();
            await writer.FlushAsync(cancellationToken);
        }

        await pipe.FlushAsync(cancellationToken);
    }

    private async ValueTask<string?> WritePagesAsync(Utf8JsonWriter writer, PipeWriter pipe, CancellationToken cancellationToken)
    {
        var page = first;
        var remaining = plan.Limit;
        while (true)
        {
            var count = Math.Min(remaining, page.Items.Count);
            for (var i = 0; i < count; i++)
            {
                WriteDocument(writer, pipe, page.Items[i]);
            }

            await writer.FlushAsync(cancellationToken);
            var flushed = await pipe.FlushAsync(cancellationToken);
            remaining -= count;
            if (flushed.IsCanceled || flushed.IsCompleted || remaining <= 0 || page.NextCursor is not { Length: > 0 } cursor)
            {
                return null;
            }

            var next = await engine.QueryAsync(
                dbKey,
                collection,
                plan.Query with { Cursor = cursor, Limit = Math.Min(plan.Query.Limit, remaining) },
                cancellationToken);
            if (next is not QueryResponse loaded)
            {
                return FailureOf(next);
            }

            page = loaded;
        }
    }

    private static string? FailureOf(QueryDocumentsOutcome outcome) => outcome switch
    {
        QueryResponse => null,
        CollectionNotFound nf => $"collection '{nf.Name}' was dropped during export",
        EngineValidationFailure v => v.Message,
        StorageFailure s => s.Detail,
    };

    private void WriteDocument(Utf8JsonWriter writer, PipeWriter pipe, StoredDocument document)
    {
        JsonSerializer.Serialize(writer, document, ServerJson.Options);
        if (plan.Format.LineDelimited)
        {
            writer.Flush();
            pipe.Write("\n"u8);
            writer.Reset(pipe);
        }
    }

    [LoggerMessage(EventId = 5110, Level = LogLevel.Error, Message = "Export of {Collection} aborted mid-stream (requestId {RequestId}): {Detail}")]
    private static partial void LogExportAborted(ILogger logger, string collection, string requestId, string detail);
}
