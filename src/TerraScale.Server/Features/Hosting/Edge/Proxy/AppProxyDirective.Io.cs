using System.Text.Json;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Edge.Proxy;

internal sealed partial class AppProxyDirective
{
    private async ValueTask<TimedReadResult> ReadWithTimersAsync(
        Stream stream,
        byte[] buffer,
        ProxyRunState state,
        DateTimeOffset idleDeadline,
        DateTimeOffset nextHeartbeat,
        DateTimeOffset nextAccessCheck,
        Func<bool> canHeartbeat,
        Func<ValueTask> sendHeartbeat)
    {
        var readTask = stream.ReadAsync(buffer, state.UpstreamCts.Token).AsTask();
        if (readTask.IsCompleted)
        {
            var fastBytes = await readTask.ConfigureAwait(false);
            var now = timeProvider.GetUtcNow();
            return new TimedReadResult(ReadOutcomeKind.Data, fastBytes, now + state.Parsed.IdleTimeout, nextHeartbeat, nextAccessCheck);
        }

        while (!readTask.IsCompleted)
        {
            if (state.UpstreamCts.IsCancellationRequested)
            {
                ObserveFault(readTask);
                return new TimedReadResult(ReadOutcomeKind.Cancelled, 0, idleDeadline, nextHeartbeat, nextAccessCheck);
            }

            var now = timeProvider.GetUtcNow();
            if (now >= idleDeadline)
            {
                state.UpstreamCts.Cancel();
                ObserveFault(readTask);
                return new TimedReadResult(ReadOutcomeKind.IdleTimeout, 0, idleDeadline, nextHeartbeat, nextAccessCheck);
            }

            if (now >= nextAccessCheck)
            {
                var allowed = await invoker.StillAllowedAsync(state.Request, state.UpstreamCts.Token)
                    .ConfigureAwait(false);
                if (!allowed)
                {
                    state.UpstreamCts.Cancel();
                    ObserveFault(readTask);
                    return new TimedReadResult(ReadOutcomeKind.AccessDenied, 0, idleDeadline, nextHeartbeat, nextAccessCheck);
                }

                nextAccessCheck = timeProvider.GetUtcNow() + options.AccessCheckInterval;
                continue;
            }

            if (now >= nextHeartbeat)
            {
                if (canHeartbeat())
                {
                    try
                    {
                        await sendHeartbeat().ConfigureAwait(false);
                    }
                    catch
                    {
                        ObserveFault(readTask);
                        throw;
                    }
                }

                nextHeartbeat = timeProvider.GetUtcNow() + options.HeartbeatInterval;
                continue;
            }

            var wake = idleDeadline;
            if (nextHeartbeat < wake)
            {
                wake = nextHeartbeat;
            }

            if (nextAccessCheck < wake)
            {
                wake = nextAccessCheck;
            }

            var delay = wake - now;
            if (delay <= TimeSpan.Zero)
            {
                continue;
            }

            using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(state.UpstreamCts.Token);
            var delayTask = Task.Delay(delay, timeProvider, delayCts.Token);
            var completed = await Task.WhenAny(readTask, delayTask).ConfigureAwait(false);
            if (completed == readTask)
            {
                await delayCts.CancelAsync().ConfigureAwait(false);
                break;
            }

            if (state.UpstreamCts.IsCancellationRequested)
            {
                ObserveFault(readTask);
                return new TimedReadResult(ReadOutcomeKind.Cancelled, 0, idleDeadline, nextHeartbeat, nextAccessCheck);
            }
        }

        var bytesRead = await readTask.ConfigureAwait(false);
        return new TimedReadResult(
            ReadOutcomeKind.Data,
            bytesRead,
            timeProvider.GetUtcNow() + state.Parsed.IdleTimeout,
            nextHeartbeat,
            nextAccessCheck);
    }

    private async ValueTask<bool> RecheckAccessAsync(
        ProxyRunState state,
        bool isEventStream,
        bool started,
        bool atBoundary)
    {
        var allowed = await invoker.StillAllowedAsync(state.Request, state.UpstreamCts.Token)
            .ConfigureAwait(false);
        if (allowed)
        {
            return true;
        }

        state.UpstreamCts.Cancel();
        await HandleStreamErrorAsync(
                state,
                isEventStream,
                started,
                atBoundary,
                StatusCodes.Status403Forbidden,
                "forbidden",
                "Access to the stream was revoked.")
            .ConfigureAwait(false);
        return false;
    }

    private async ValueTask StartResponseAsync(ProxyRunState state, HttpResponse response)
    {
        using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(
            state.Request.Http.RequestAborted,
            state.UpstreamCts.Token);
        writeCts.CancelAfter(options.ClientWriteTimeout);
        try
        {
            await response.StartAsync(writeCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (state.Request.Http.RequestAborted.IsCancellationRequested)
        {
            throw new ClientWriteException("client_disconnected");
        }
        catch (OperationCanceledException)
        {
            throw new ClientWriteException("client_slow");
        }
        catch (IOException)
        {
            throw new ClientWriteException("client_disconnected");
        }
    }

    private ValueTask WriteClientChunkAsync(ProxyRunState state, HttpResponse response, ReadOnlyMemory<byte> chunk) =>
        WriteClientChunkCoreAsync(state, response, chunk, includeUpstreamCancel: true);

    private ValueTask WriteFinalErrorChunkAsync(ProxyRunState state, HttpResponse response, ReadOnlyMemory<byte> chunk) =>
        WriteClientChunkCoreAsync(state, response, chunk, includeUpstreamCancel: false);

    private async ValueTask WriteClientChunkCoreAsync(
        ProxyRunState state,
        HttpResponse response,
        ReadOnlyMemory<byte> chunk,
        bool includeUpstreamCancel)
    {
        using var writeCts = includeUpstreamCancel
            ? CancellationTokenSource.CreateLinkedTokenSource(state.Request.Http.RequestAborted, state.UpstreamCts.Token)
            : CancellationTokenSource.CreateLinkedTokenSource(state.Request.Http.RequestAborted);
        writeCts.CancelAfter(options.ClientWriteTimeout);
        try
        {
            await response.Body.WriteAsync(chunk, writeCts.Token).ConfigureAwait(false);
            await response.Body.FlushAsync(writeCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (state.Request.Http.RequestAborted.IsCancellationRequested)
        {
            throw new ClientWriteException("client_disconnected");
        }
        catch (OperationCanceledException)
        {
            throw new ClientWriteException("client_slow");
        }
        catch (IOException)
        {
            throw new ClientWriteException("client_disconnected");
        }
    }

    private async ValueTask HandleCancellationAsync(
        ProxyRunState state,
        bool isEventStream,
        bool started,
        bool atBoundary)
    {
        if (state.Request.Http.RequestAborted.IsCancellationRequested)
        {
            state.Status = 499;
            state.ErrorCode = "client_disconnected";
            state.LogLevel = AppLogLevel.Info;
            return;
        }

        var outcome = ClassifyCancel(state.Request.Http.RequestAborted, state.TotalToken);
        await HandleStreamErrorAsync(
                state,
                isEventStream,
                started,
                atBoundary,
                outcome.Status,
                outcome.Code,
                outcome.Message)
            .ConfigureAwait(false);
    }

    private async ValueTask HandleStreamErrorAsync(
        ProxyRunState state,
        bool isEventStream,
        bool started,
        bool atBoundary,
        int errorStatus,
        string code,
        string message,
        bool recordError = true)
    {
        state.ErrorCode = code;
        state.LogLevel = AppLogLevel.Warn;
        if (recordError && errorStatus >= StatusCodes.Status500InternalServerError)
        {
            var mode = state.Parsed.Transform is null ? "pipe" : "transform";
            var route = state.Parsed.Transform is { Length: > 0 } exportName ? "/" + exportName : state.Request.Path;
            CaptureProxyError(state.Request, code, message, errorStatus, mode, route);
        }

        var response = state.Request.Http.Response;

        if (!started && !response.HasStarted)
        {
            state.Status = errorStatus;
            await WriteErrorAnswerAsync(response, errorStatus, code, message, CancellationToken.None)
                .ConfigureAwait(false);
            return;
        }

        state.Status = response.StatusCode;
        if (!isEventStream)
        {
            state.Request.Http.Abort();
            return;
        }

        try
        {
            var payload = JsonSerializer.SerializeToUtf8Bytes(
                new ErrorEventPayload(code, message),
                HostingJson.Options);
            using var frame = new MemoryStream(payload.Length + 64);
            if (!atBoundary)
            {
                frame.Write(DoubleNewlineBytes);
            }

            frame.Write("event: error\ndata: "u8);
            frame.Write(payload);
            frame.Write(DoubleNewlineBytes);
            var bytes = frame.ToArray();
            await WriteFinalErrorChunkAsync(state, response, bytes).ConfigureAwait(false);
            state.ResponseBytes += bytes.Length;
        }
        catch (ClientWriteException)
        {
        }
    }

    private static async ValueTask WriteErrorAnswerAsync(
        HttpResponse response,
        int status,
        string code,
        string message,
        CancellationToken cancellationToken)
    {
        if (response.HasStarted)
        {
            return;
        }

        response.StatusCode = status;
        response.ContentType = "application/json";
        response.Headers.CacheControl = "no-store";
        var body = JsonSerializer.SerializeToUtf8Bytes(
            new ProxyErrorEnvelope(new ErrorEventPayload(code, message)),
            HostingJson.Options);
        try
        {
            await response.Body.WriteAsync(body, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
        }
    }

    private static CancelOutcome ClassifyCancel(CancellationToken clientAborted, CancellationToken totalToken)
    {
        if (clientAborted.IsCancellationRequested)
        {
            return new CancelOutcome(499, "client_disconnected", "The client disconnected.", AppLogLevel.Info);
        }

        if (totalToken.IsCancellationRequested)
        {
            return new CancelOutcome(StatusCodes.Status504GatewayTimeout, "timeout", "The proxy stream reached the time limit.", AppLogLevel.Warn);
        }

        return new CancelOutcome(StatusCodes.Status503ServiceUnavailable, "unavailable", "The proxy stream was stopped.", AppLogLevel.Warn);
    }

    private static void ObserveFault(Task task) =>
        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    private static int MapFailureStatus(string code) => code switch
    {
        "invalid_request" => StatusCodes.Status400BadRequest,
        "forbidden" => StatusCodes.Status403Forbidden,
        "blocked_address" => StatusCodes.Status403Forbidden,
        "not_found" => StatusCodes.Status404NotFound,
        "conflict" => StatusCodes.Status409Conflict,
        "wrong_region" => StatusCodes.Status409Conflict,
        "precondition_failed" => StatusCodes.Status412PreconditionFailed,
        "limit_exceeded" => StatusCodes.Status429TooManyRequests,
        "quota_exceeded" => StatusCodes.Status429TooManyRequests,
        "unavailable" => StatusCodes.Status503ServiceUnavailable,
        "timeout" => StatusCodes.Status504GatewayTimeout,
        "upstream_failed" => StatusCodes.Status502BadGateway,
        _ => StatusCodes.Status500InternalServerError,
    };

    private enum ReadOutcomeKind
    {
        Data,
        IdleTimeout,
        Cancelled,
        AccessDenied,
        Stopped,
    }

    private readonly record struct TimedReadResult(
        ReadOutcomeKind Outcome,
        int BytesRead,
        DateTimeOffset IdleDeadline,
        DateTimeOffset NextHeartbeat,
        DateTimeOffset NextAccessCheck);

    private readonly record struct CancelOutcome(int Status, string Code, string Message, AppLogLevel Level);

    private sealed record ErrorEventPayload(string Code, string Message);

    private sealed record ProxyErrorEnvelope(ErrorEventPayload Error);

    private sealed class ClientWriteException(string errorCode) : Exception(errorCode)
    {
        public string ErrorCode { get; } = errorCode;
    }

}
