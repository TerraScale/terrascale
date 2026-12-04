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

    private static string Capture(Exception exception, HttpContext context)
    {
        exception.Data[nameof(CrashBarrier)] = context.TraceIdentifier;
        return SentrySdk.CaptureException(exception).ToString();
    }

    [LoggerMessage(EventId = 9000, Level = LogLevel.Error, Message = "Unhandled exception for {Method} {Path} (request {RequestId}, event {EventId})")]
    private static partial void LogUnhandled(ILogger logger, Exception exception, string method, string path, string requestId, string eventId);

    [LoggerMessage(EventId = 9001, Level = LogLevel.Debug, Message = "Client disconnected during {Method} {Path}")]
    private static partial void LogClientDisconnected(ILogger logger, string method, string path);
}
