using System.Globalization;
using TerraScale.Engine;

namespace TerraScale.Server.Infrastructure;

public sealed partial class StorageFailureResult(StorageFailure failure) : IResult, IStatusCodeHttpResult
{
    public const string QueryTimeoutCode = "query_timeout";

    public const string StorageBusyCode = "storage_busy";

    public const int QueryTimeoutRetryAfterSeconds = 2;

    public const int StorageBusyRetryAfterSeconds = 1;

    public int StatusCode => failure.Kind switch
    {
        StorageFault => StatusCodes.Status500InternalServerError,
        StorageTimedOut => StatusCodes.Status504GatewayTimeout,
        StorageContended => StatusCodes.Status503ServiceUnavailable,
    };

    int? IStatusCodeHttpResult.StatusCode => StatusCode;

    public Task ExecuteAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        return failure.Kind switch
        {
            StorageFault => new ApiErrorResult(StatusCodes.Status500InternalServerError, "storage_error", failure.Detail).ExecuteAsync(httpContext),
            StorageTimedOut timedOut => WriteRetryableAsync(
                httpContext,
                StatusCodes.Status504GatewayTimeout,
                QueryTimeoutCode,
                $"The request exceeded its {(long)timedOut.Budget.TotalMilliseconds} ms time budget and was stopped; nothing was written. Narrow the filter, lower the limit or the includes, or index the filtered and sorted fields.",
                QueryTimeoutRetryAfterSeconds),
            StorageContended => WriteRetryableAsync(
                httpContext,
                StatusCodes.Status503ServiceUnavailable,
                StorageBusyCode,
                "The database is busy with other writes; nothing was written. Retry after the Retry-After delay.",
                StorageBusyRetryAfterSeconds),
        };
    }

    private Task WriteRetryableAsync(HttpContext httpContext, int statusCode, string code, string message, int retryAfterSeconds)
    {
        var logger = httpContext.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("TerraScale.Server.ApiErrors");
        if (logger is not null)
        {
            LogRetryableStorage(logger, code, httpContext.TraceIdentifier, failure.Detail);
        }

        httpContext.Response.StatusCode = statusCode;
        httpContext.Response.Headers.RetryAfter = retryAfterSeconds.ToString(CultureInfo.InvariantCulture);
        return httpContext.Response.WriteAsJsonAsync(
            new ApiError(code, message, httpContext.TraceIdentifier),
            ServerJson.Options,
            contentType: null,
            httpContext.RequestAborted);
    }

    [LoggerMessage(EventId = 5101, Level = LogLevel.Warning, Message = "Request stopped with {Code} (requestId {RequestId}): {Detail}")]
    private static partial void LogRetryableStorage(ILogger logger, string code, string requestId, string detail);
}
