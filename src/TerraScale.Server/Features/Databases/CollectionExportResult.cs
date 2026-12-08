using Microsoft.Net.Http.Headers;
using TerraScale.Engine;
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
    ExportPlan plan) : IResult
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

        var outcome = await engine.ExportCollectionAsync(
            dbKey,
            collection,
            plan.Query with { Limit = plan.Limit, IncludeTotal = false },
            plan.Format.LineDelimited,
            response.BodyWriter,
            cancellationToken);

        var error = outcome switch
        {
            ExportCompleted => (IResult?)null,
            CollectionNotFound nf => RequestAuth.MapEngineError(nf),
            EngineValidationFailure v => RequestAuth.MapEngineError(v),
            StorageFailure s => RequestAuth.MapEngineError(s),
        };
        if (error is null)
        {
            return;
        }

        if (!response.HasStarted)
        {
            response.Headers.Remove(HeaderNames.ContentDisposition);
            await error.ExecuteAsync(httpContext);
            return;
        }

        var detail = outcome switch
        {
            ExportCompleted => string.Empty,
            CollectionNotFound nf => $"collection '{nf.Name}' was dropped during export",
            EngineValidationFailure v => v.Message,
            StorageFailure s => s.Detail,
        };
        var logger = httpContext.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("TerraScale.Server.Export");
        if (logger is not null)
        {
            LogExportAborted(logger, collection, httpContext.TraceIdentifier, detail);
        }

        httpContext.Abort();
    }

    [LoggerMessage(EventId = 5110, Level = LogLevel.Error, Message = "Export of {Collection} aborted mid-stream (requestId {RequestId}): {Detail}")]
    private static partial void LogExportAborted(ILogger logger, string collection, string requestId, string detail);
}
