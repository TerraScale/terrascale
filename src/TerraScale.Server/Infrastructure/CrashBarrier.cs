namespace TerraScale.Server.Infrastructure;

public sealed partial class CrashBarrier(RequestDelegate next, ILogger<CrashBarrier> logger)
{
    public const string ErrorCode = "internal_error";
    public const string ErrorMessage = "An unexpected error occurred. Quote the request id when contacting support.";
    public const string NoStore = "no-store";

    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        try
        {
            await next(context);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            LogClientDisconnected(logger, context.Request.Method, context.Request.Path.Value ?? "/");
        }
        catch (BadHttpRequestException rejected) when (!context.Response.HasStarted)
        {
            LogRejected(logger, context.Request.Method, context.Request.Path.Value ?? "/", rejected.StatusCode, rejected.Message, context.TraceIdentifier);
            context.Response.Clear();
            context.Response.StatusCode = rejected.StatusCode;
            context.Response.Headers.CacheControl = NoStore;
            await context.Response.WriteAsJsonAsync(
                new ApiError(RejectedCode(rejected.StatusCode), RejectedMessage(rejected.StatusCode), context.TraceIdentifier),
                ServerJson.Options,
                contentType: "application/json; charset=utf-8",
                cancellationToken: CancellationToken.None);
        }
        catch (Exception exception) when (!context.Response.HasStarted)
        {
            LogUnhandled(logger, exception, context.Request.Method, context.Request.Path.Value ?? "/", context.TraceIdentifier);
            context.Response.Clear();
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            context.Response.Headers.CacheControl = NoStore;
            await context.Response.WriteAsJsonAsync(
                new ApiError(ErrorCode, ErrorMessage, context.TraceIdentifier),
                ServerJson.Options,
                contentType: "application/json; charset=utf-8",
                cancellationToken: CancellationToken.None);
        }
    }

    public static string RejectedCode(int statusCode) => statusCode switch
    {
        StatusCodes.Status413PayloadTooLarge => "payload_too_large",
        StatusCodes.Status408RequestTimeout => "request_timeout",
        StatusCodes.Status431RequestHeaderFieldsTooLarge => "headers_too_large",
        StatusCodes.Status415UnsupportedMediaType => "unsupported_media_type",
        int other => other is >= 400 and < 500 ? "bad_request" : ErrorCode,
    };

    public static string RejectedMessage(int statusCode) => statusCode switch
    {
        StatusCodes.Status413PayloadTooLarge => "The request body is larger than this endpoint accepts.",
        StatusCodes.Status408RequestTimeout => "The request body was not received in time.",
        StatusCodes.Status431RequestHeaderFieldsTooLarge => "The request headers are too large.",
        StatusCodes.Status415UnsupportedMediaType => "The request media type is not supported.",
        int other => other is >= 400 and < 500 ? "The request is malformed." : ErrorMessage,
    };

    [LoggerMessage(EventId = 9000, Level = LogLevel.Error, Message = "Unhandled exception for {Method} {Path} (request {RequestId})")]
    private static partial void LogUnhandled(ILogger logger, Exception exception, string method, string path, string requestId);

    [LoggerMessage(EventId = 9002, Level = LogLevel.Information, Message = "Rejected {Method} {Path} with {StatusCode}: {Reason} (request {RequestId})")]
    private static partial void LogRejected(ILogger logger, string method, string path, int statusCode, string reason, string requestId);

    [LoggerMessage(EventId = 9001, Level = LogLevel.Debug, Message = "Client disconnected during {Method} {Path}")]
    private static partial void LogClientDisconnected(ILogger logger, string method, string path);
}
