using TerraScale.Endpoints;

namespace TerraScale.Server.Infrastructure;

public sealed partial class ApiErrorResult(int statusCode, string code, string message, ApiErrorOperation? operation = null, IReadOnlyList<string>? databases = null) : IResult, IStatusCodeHttpResult
{
    public const string InternalStorageMessage = "An internal storage error occurred. Retry later or contact support with the requestId.";
    public const string InternalErrorMessage = "An unexpected error occurred. Retry later or contact support with the requestId.";

    public int StatusCode => statusCode;

    int? IStatusCodeHttpResult.StatusCode => statusCode;

    public string Code => code;

    public ApiErrorResult At(ApiErrorOperation failed) => new(statusCode, code, message, failed, databases);

    public Task ExecuteAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        RequestErrorContext.SetCode(httpContext, code);
        var publicMessage = message;
        if (statusCode == StatusCodes.Status500InternalServerError)
        {
            var logger = httpContext.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("TerraScale.Server.ApiErrors");
            if (logger is not null)
            {
                LogInternalError(logger, code, httpContext.TraceIdentifier, message);
            }

            publicMessage = string.Equals(code, "storage_error", StringComparison.Ordinal) ? InternalStorageMessage : InternalErrorMessage;
        }

        httpContext.Response.StatusCode = statusCode;
        return httpContext.Response.WriteAsJsonAsync(
            new ApiError(code, publicMessage, httpContext.TraceIdentifier, operation, databases),
            ServerJson.Options,
            contentType: null,
            httpContext.RequestAborted);
    }

    [LoggerMessage(EventId = 5100, Level = LogLevel.Error, Message = "Request failed with {ErrorCode} (requestId {RequestId}): {Detail}")]
    private static partial void LogInternalError(ILogger logger, string errorCode, string requestId, string detail);
}
