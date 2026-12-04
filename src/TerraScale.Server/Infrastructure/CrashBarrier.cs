using Sentry;

namespace TerraScale.Server.Infrastructure;

public sealed partial class CrashBarrier(RequestDelegate next, ILogger<CrashBarrier> logger)
{
    public const string ErrorCode = "internal_error";
    public const string ErrorMessage = "An unexpected error occurred. Quote the request id when contacting support.";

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
            LogRejected(logger, context.Request.Method, context.Request.Path.Value ?? "/", rejected.StatusCode, rejected.Message);
            context.Response.Clear();
            context.Response.StatusCode = rejected.StatusCode;
            context.Response.Headers.CacheControl = "no-store";
            await context.Response.WriteAsJsonAsync(
                new ApiError(RejectedCode(rejected.StatusCode), rejected.Message, context.TraceIdentifier),
                ServerJson.Options,
                contentType: "application/json; charset=utf-8",
                cancellationToken: CancellationToken.None);
        }
        catch (Exception exception) when (!context.Response.HasStarted)
        {
            var eventId = Capture(exception, context);
            LogUnhandled(logger, exception, context.Request.Method, context.Request.Path.Value ?? "/", context.TraceIdentifier, eventId);
            context.Response.Clear();
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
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

    private static string Capture(Exception exception, HttpContext context)
    {
        exception.Data[nameof(CrashBarrier)] = context.TraceIdentifier;
        return SentrySdk.CaptureException(exception).ToString();
    }

    [LoggerMessage(EventId = 9000, Level = LogLevel.Error, Message = "Unhandled exception for {Method} {Path} (request {RequestId}, event {EventId})")]
    private static partial void LogUnhandled(ILogger logger, Exception exception, string method, string path, string requestId, string eventId);

    [LoggerMessage(EventId = 9002, Level = LogLevel.Information, Message = "Rejected {Method} {Path} with {StatusCode}: {Reason}")]
    private static partial void LogRejected(ILogger logger, string method, string path, int statusCode, string reason);

    [LoggerMessage(EventId = 9001, Level = LogLevel.Debug, Message = "Client disconnected during {Method} {Path}")]
    private static partial void LogClientDisconnected(ILogger logger, string method, string path);
}
