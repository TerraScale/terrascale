using System.Runtime.ExceptionServices;
using Sentry;
using TerraScale.Endpoints;

namespace TerraScale.Server.Infrastructure;

public sealed partial class CrashBarrier(RequestDelegate next, ILogger<CrashBarrier> logger, StalledWorkWatchdog watchdog, ServerConfig? config = null)
{
    internal const int UnhandledEventId = 9000;
    public const string ErrorCode = "internal_error";
    public const string ErrorMessage = "An unexpected error occurred. Quote the request id when contacting support.";
    public const string NoStore = "no-store";

    public const string FrameAncestorsNone = "frame-ancestors 'none'";

    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var ticket = watchdog.Enter(context);
        try
        {
            var task = next(context);
            if (task.IsCompletedSuccessfully)
            {
                watchdog.Exit(ticket);
                return Task.CompletedTask;
            }

            return AwaitAsync(context, task, ticket);
        }
        catch (Exception exception)
        {
            watchdog.Exit(ticket);
            return HandleExceptionAsync(context, exception);
        }
    }

    private async Task AwaitAsync(HttpContext context, Task pending, long ticket)
    {
        try
        {
            await pending;
        }
        catch (Exception exception)
        {
            await HandleExceptionAsync(context, exception);
        }
        finally
        {
            watchdog.Exit(ticket);
        }
    }

    private Task HandleExceptionAsync(HttpContext context, Exception exception)
    {
        if (exception is OperationCanceledException && context.RequestAborted.IsCancellationRequested)
        {
            LogClientDisconnected(logger, context.Request.Method, context.Request.Path.Value ?? "/");
            return Task.CompletedTask;
        }

        if (exception is BadHttpRequestException rejected && !context.Response.HasStarted)
        {
            LogRejected(logger, context.Request.Method, context.Request.Path.Value ?? "/", rejected.StatusCode, rejected.Message, context.TraceIdentifier);
            ResetErrorResponse(context, rejected.StatusCode);
            var rejectedCode = RejectedCode(rejected.StatusCode);
            RequestErrorContext.SetCode(context, rejectedCode);
            return context.Response.WriteAsJsonAsync(
                new ApiError(rejectedCode, RejectedMessage(rejected.StatusCode), context.TraceIdentifier),
                ServerJson.Options,
                contentType: "application/json; charset=utf-8",
                cancellationToken: CancellationToken.None);
        }

        if (!context.Response.HasStarted)
        {
            CaptureUnhandled(context, exception);
            LogUnhandled(logger, exception, context.Request.Method, context.Request.Path.Value ?? "/", context.TraceIdentifier);
            ResetErrorResponse(context, StatusCodes.Status500InternalServerError);
            RequestErrorContext.SetCode(context, ErrorCode);
            return context.Response.WriteAsJsonAsync(
                new ApiError(ErrorCode, ErrorMessage, context.TraceIdentifier),
                ServerJson.Options,
                contentType: "application/json; charset=utf-8",
                cancellationToken: CancellationToken.None);
        }

        CaptureUnhandled(context, exception);
        ExceptionDispatchInfo.Capture(exception).Throw();
        return Task.CompletedTask;
    }

    private void CaptureUnhandled(HttpContext context, Exception exception)
    {
        if (SentrySdk.IsEnabled)
        {
            SentrySdk.CaptureException(exception, scope => TelemetryConfig.ApplyScope(scope, context, config));
        }
    }

    private static void ResetErrorResponse(HttpContext context, int statusCode)
    {
        var headers = context.Response.Headers;
        var hsts = headers.StrictTransportSecurity;
        var referrer = headers["Referrer-Policy"];
        var frameOptions = headers.XFrameOptions;
        var csp = headers.ContentSecurityPolicy;
        context.Response.Clear();
        context.Response.StatusCode = statusCode;
        headers[RequestIdentity.Header] = context.TraceIdentifier;
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = referrer.Count > 0 ? referrer : "strict-origin-when-cross-origin";
        if (hsts.Count > 0)
        {
            headers.StrictTransportSecurity = hsts;
        }

        headers.XFrameOptions = frameOptions.Count > 0 ? frameOptions : "DENY";
        headers.ContentSecurityPolicy = csp.Count > 0 ? csp : FrameAncestorsNone;
        headers.CacheControl = NoStore;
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

    [LoggerMessage(EventId = UnhandledEventId, Level = LogLevel.Error, Message = "Unhandled exception for {Method} {Path} (request {RequestId})")]
    private static partial void LogUnhandled(ILogger logger, Exception exception, string method, string path, string requestId);

    [LoggerMessage(EventId = 9002, Level = LogLevel.Information, Message = "Rejected {Method} {Path} with {StatusCode}: {Reason} (request {RequestId})")]
    private static partial void LogRejected(ILogger logger, string method, string path, int statusCode, string reason, string requestId);

    [LoggerMessage(EventId = 9001, Level = LogLevel.Debug, Message = "Client disconnected during {Method} {Path}")]
    private static partial void LogClientDisconnected(ILogger logger, string method, string path);
}
