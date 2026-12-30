using System.Globalization;
using TerraScale.Endpoints;
using TerraScale.Engine;

namespace TerraScale.Server.Infrastructure;

public sealed partial class StorageFailureResult(StorageFailure failure) : IResult, IStatusCodeHttpResult
{
    public const string QueryTimeoutCode = "query_timeout";

    public const string WriteTimeoutCode = "write_timeout";

    public const string TransactionTimeoutCode = "transaction_timeout";

    public const string StorageBusyCode = "storage_busy";

    public const int StorageBusyRetryAfterSeconds = 1;

    public const string NodeRetiringCode = "node_retiring";

    public const int NodeRetiringRetryAfterSeconds = 2;

    public int StatusCode => failure.Kind switch
    {
        StorageFault => StatusCodes.Status500InternalServerError,
        StorageTimedOut => StatusCodes.Status504GatewayTimeout,
        StorageContended => StatusCodes.Status503ServiceUnavailable,
        StorageWriteTimedOut => StatusCodes.Status504GatewayTimeout,
        StorageNodeRetiring => StatusCodes.Status503ServiceUnavailable,
        StorageTransactionTimedOut => StatusCodes.Status422UnprocessableEntity,
        StorageStrongUnavailable or StorageStrongUndecided => StatusCodes.Status503ServiceUnavailable,
    };

    int? IStatusCodeHttpResult.StatusCode => StatusCode;

    public Task ExecuteAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        return failure.Kind switch
        {
            StorageFault => WriteStoppedAsync(
                httpContext,
                StatusCodes.Status500InternalServerError,
                "storage_error",
                "A storage error occurred. Retry the request.",
                retryAfterSeconds: null),
            StorageTimedOut timedOut => WriteStoppedAsync(
                httpContext,
                StatusCodes.Status504GatewayTimeout,
                QueryTimeoutCode,
                $"The request exceeded its {(long)timedOut.Budget.TotalMilliseconds} ms time budget and was stopped; nothing was written. The same request will time out again: narrow the filter, lower the limit or the includes, or index the filtered and sorted fields.",
                retryAfterSeconds: null),
            StorageWriteTimedOut timedOut => WriteStoppedAsync(
                httpContext,
                StatusCodes.Status504GatewayTimeout,
                WriteTimeoutCode,
                $"The write did not finish within its {(long)timedOut.Budget.TotalMilliseconds} ms write budget and was rolled back; nothing was applied. The batch is too large to apply in one transaction: split it into smaller batches with fewer or smaller documents.",
                retryAfterSeconds: null),
            StorageTransactionTimedOut timedOut => WriteStoppedAsync(
                httpContext,
                StatusCodes.Status422UnprocessableEntity,
                TransactionTimeoutCode,
                $"The transaction needed more than its {(long)timedOut.Budget.TotalMilliseconds} ms of writer time and was rolled back; nothing was applied. The same request will run out of time again: split it into smaller transactions or remove the slow operations.",
                retryAfterSeconds: null),
            StorageContended => WriteStoppedAsync(
                httpContext,
                StatusCodes.Status503ServiceUnavailable,
                StorageBusyCode,
                "The database is busy with other writes; nothing was written. Retry after the Retry-After delay.",
                StorageBusyRetryAfterSeconds),
            StorageNodeRetiring => WriteStoppedAsync(
                httpContext,
                StatusCodes.Status503ServiceUnavailable,
                NodeRetiringCode,
                DocumentEngine.LocalWritesSealedDetail,
                NodeRetiringRetryAfterSeconds),
            StorageStrongUnavailable => WriteStoppedAsync(
                httpContext,
                StatusCodes.Status503ServiceUnavailable,
                Features.Consistency.StrongAuthority.UnavailableCode,
                DocumentEngine.StrongUnavailableDetail,
                StorageBusyRetryAfterSeconds),
            StorageStrongUndecided => WriteStoppedAsync(
                httpContext,
                StatusCodes.Status503ServiceUnavailable,
                Features.Consistency.StrongAuthority.UndecidedCode,
                DocumentEngine.StrongUndecidedDetail,
                retryAfterSeconds: null),
        };
    }

    private Task WriteStoppedAsync(HttpContext httpContext, int statusCode, string code, string message, int? retryAfterSeconds)
    {
        var logger = httpContext.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("TerraScale.Server.ApiErrors");
        if (logger is not null)
        {
            LogStoppedStorage(logger, code, httpContext.TraceIdentifier, failure.Detail);
        }

        RequestErrorContext.SetCode(httpContext, code);
        httpContext.Response.StatusCode = statusCode;
        if (retryAfterSeconds is int seconds)
        {
            httpContext.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        }
        return httpContext.Response.WriteAsJsonAsync(
            new ApiError(code, message, httpContext.TraceIdentifier),
            ServerJson.Options,
            contentType: null,
            httpContext.RequestAborted);
    }

    [LoggerMessage(EventId = 5101, Level = LogLevel.Warning, Message = "Request stopped with {ErrorCode} (requestId {RequestId}): {Detail}")]
    private static partial void LogStoppedStorage(ILogger logger, string errorCode, string requestId, string detail);
}
