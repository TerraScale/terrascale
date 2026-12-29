using System.Buffers;
using System.Text;
using System.Text.Json;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Edge.Proxy;

internal sealed partial class AppProxyDirective
{
    private async ValueTask TransformAsync(ProxyRunState state)
    {
        var upstream = state.Upstream;
        var response = state.Request.Http.Response;
        var upstreamStatus = (int)upstream.StatusCode;

        if (upstreamStatus >= 400)
        {
            var errorStatus = upstreamStatus switch
            {
                StatusCodes.Status429TooManyRequests => StatusCodes.Status429TooManyRequests,
                StatusCodes.Status504GatewayTimeout => StatusCodes.Status504GatewayTimeout,
                _ => StatusCodes.Status502BadGateway,
            };
            var errorCode = upstreamStatus switch
            {
                StatusCodes.Status429TooManyRequests => "quota_exceeded",
                StatusCodes.Status504GatewayTimeout => "timeout",
                _ => "upstream_failed",
            };
            state.Status = errorStatus;
            state.ErrorCode = errorCode;
            state.LogLevel = AppLogLevel.Warn;
            if (upstreamStatus != StatusCodes.Status429TooManyRequests)
            {
                CaptureProxyError(
                    state.Request,
                    errorCode,
                    $"The upstream request failed with HTTP {upstreamStatus}.",
                    errorStatus,
                    "transform");
            }

            await WriteErrorAnswerAsync(
                    response,
                    errorStatus,
                    errorCode,
                    "The upstream request failed.",
                    CancellationToken.None)
                .ConfigureAwait(false);
            return;
        }

        if (!AppProxyHeaders.IsEventStream(upstream))
        {
            state.Status = StatusCodes.Status502BadGateway;
            state.ErrorCode = "upstream_failed";
            state.LogLevel = AppLogLevel.Warn;
            CaptureProxyError(
                state.Request,
                "upstream_failed",
                "The upstream response is not an event stream.",
                StatusCodes.Status502BadGateway,
                "transform");
            await WriteErrorAnswerAsync(
                    response,
                    StatusCodes.Status502BadGateway,
                    "upstream_failed",
                    "The upstream response is not an event stream.",
                    CancellationToken.None)
                .ConfigureAwait(false);
            return;
        }

        using var parser = new SseEventParser(options.MaxEventBytes, options.MaxLineBytes, options.MaxEventNameBytes);
        var buffer = ArrayPool<byte>.Shared.Rent(options.ReadBufferBytes);
        var started = false;
        JsonElement? transformState = null;
        var exportName = state.Parsed.Transform!;

        try
        {
            await using var stream = await upstream.Content
                .ReadAsStreamAsync(state.UpstreamCts.Token)
                .ConfigureAwait(false);

            var now = timeProvider.GetUtcNow();
            var idleDeadline = now + state.Parsed.IdleTimeout;
            var nextHeartbeat = now + options.HeartbeatInterval;
            var nextAccessCheck = now + options.AccessCheckInterval;

            while (true)
            {
                if (state.UpstreamCts.IsCancellationRequested)
                {
                    await HandleCancellationAsync(state, isEventStream: true, started, atBoundary: true)
                        .ConfigureAwait(false);
                    return;
                }

                if (timeProvider.GetUtcNow() >= nextAccessCheck)
                {
                    if (!await RecheckAccessAsync(state, isEventStream: true, started, atBoundary: true)
                            .ConfigureAwait(false))
                    {
                        return;
                    }

                    nextAccessCheck = timeProvider.GetUtcNow() + options.AccessCheckInterval;
                }

                var readResult = await ReadWithTimersAsync(
                        stream,
                        buffer,
                        state,
                        idleDeadline,
                        nextHeartbeat,
                        nextAccessCheck,
                        static () => true,
                        async () =>
                        {
                            if (!started)
                            {
                                response.StatusCode = StatusCodes.Status200OK;
                                AppProxyHeaders.ApplyEventStreamHeaders(response);
                                state.Status = StatusCodes.Status200OK;
                                await StartResponseAsync(state, response).ConfigureAwait(false);
                                started = true;
                            }

                            await WriteClientChunkAsync(state, response, HeartbeatBytes).ConfigureAwait(false);
                        })
                    .ConfigureAwait(false);

                idleDeadline = readResult.IdleDeadline;
                nextHeartbeat = readResult.NextHeartbeat;
                nextAccessCheck = readResult.NextAccessCheck;

                if (readResult.Outcome is ReadOutcomeKind.Stopped)
                {
                    return;
                }

                if (readResult.Outcome is ReadOutcomeKind.IdleTimeout)
                {
                    await HandleStreamErrorAsync(
                            state,
                            isEventStream: true,
                            started,
                            atBoundary: true,
                            StatusCodes.Status504GatewayTimeout,
                            "timeout",
                            "The upstream stream timed out.")
                        .ConfigureAwait(false);
                    return;
                }

                if (readResult.Outcome is ReadOutcomeKind.Cancelled)
                {
                    await HandleCancellationAsync(state, isEventStream: true, started, atBoundary: true)
                        .ConfigureAwait(false);
                    return;
                }

                if (readResult.Outcome is ReadOutcomeKind.AccessDenied)
                {
                    await HandleStreamErrorAsync(
                            state,
                            isEventStream: true,
                            started,
                            atBoundary: true,
                            StatusCodes.Status403Forbidden,
                            "forbidden",
                            "Access to the stream was revoked.")
                        .ConfigureAwait(false);
                    return;
                }

                if (readResult.BytesRead == 0)
                {
                    if (!started)
                    {
                        response.StatusCode = StatusCodes.Status200OK;
                        AppProxyHeaders.ApplyEventStreamHeaders(response);
                        state.Status = StatusCodes.Status200OK;
                        await StartResponseAsync(state, response).ConfigureAwait(false);
                    }
                    else
                    {
                        state.Status = response.StatusCode;
                    }

                    return;
                }

                var feedResult = parser.Feed(buffer.AsSpan(0, readResult.BytesRead));
                IReadOnlyList<SseEvent> batch = [];
                switch (feedResult)
                {
                    case SseEventsBatch ok:
                        batch = ok.Events;
                        break;
                    case HostFailure feedFailure:
                        state.UpstreamCts.Cancel();
                        await HandleStreamErrorAsync(
                                state,
                                isEventStream: true,
                                started,
                                atBoundary: true,
                                StatusCodes.Status502BadGateway,
                                feedFailure.Code,
                                feedFailure.Message)
                            .ConfigureAwait(false);
                        return;
                }

                for (var i = 0; i < batch.Count; i++)
                {
                    if (state.UpstreamCts.IsCancellationRequested)
                    {
                        await HandleCancellationAsync(state, isEventStream: true, started, atBoundary: true)
                            .ConfigureAwait(false);
                        return;
                    }

                    if (timeProvider.GetUtcNow() >= nextAccessCheck)
                    {
                        if (!await RecheckAccessAsync(state, isEventStream: true, started, atBoundary: true)
                                .ConfigureAwait(false))
                        {
                            return;
                        }

                        nextAccessCheck = timeProvider.GetUtcNow() + options.AccessCheckInterval;
                    }

                    var sseEvent = batch[i];
                    var inputPayload = new AppProxyTransformOutput.TransformInput(sseEvent.Event, sseEvent.Data, state.EventCount, transformState);
                    var inputMeta = JsonSerializer.SerializeToElement(inputPayload, HostingJson.Options);
                    state.EventCount++;

                    var callResult = await invoker.InvokeCurrentAsync(
                            state.Request.Key,
                            AppTrigger.Proxy,
                            state.Request.User,
                            state.Request.Tenant,
                            new AppCall(exportName, inputMeta),
                            state.UpstreamCts.Token)
                        .ConfigureAwait(false);

                    AppCallOutput callOutput = null!;
                    switch (callResult)
                    {
                        case AppCallOutput ok:
                            callOutput = ok;
                            break;
                        case HostingError callError:
                            state.UpstreamCts.Cancel();
                            await HandleStreamErrorAsync(
                                    state,
                                    isEventStream: true,
                                    started,
                                    atBoundary: true,
                                    AppProxyTransformOutput.MapHostingErrorStatus(callError),
                                    AppProxyTransformOutput.MapHostingErrorCode(callError),
                                    "The stream transform failed.",
                                    recordError: false)
                                .ConfigureAwait(false);
                            return;
                    }

                    var parsedOutput = AppProxyTransformOutput.Parse(callOutput.Meta, transformState, options);
                    AppProxyTransformOutput.ParsedTransformOutput outputData = null!;
                    switch (parsedOutput)
                    {
                        case AppProxyTransformOutput.ParsedTransformOutput ok:
                            outputData = ok;
                            break;
                        case HostFailure outputFailure:
                            state.UpstreamCts.Cancel();
                            await HandleStreamErrorAsync(
                                    state,
                                    isEventStream: true,
                                    started,
                                    atBoundary: true,
                                    StatusCodes.Status502BadGateway,
                                    outputFailure.Code,
                                    outputFailure.Message)
                                .ConfigureAwait(false);
                            return;
                    }

                    transformState = outputData.NextState;

                    if (outputData.FormattedBytes.Length > 0)
                    {
                        if (state.ResponseBytes + outputData.FormattedBytes.Length > options.MaxResponseBytes)
                        {
                            state.UpstreamCts.Cancel();
                            await HandleStreamErrorAsync(
                                    state,
                                    isEventStream: true,
                                    started,
                                    atBoundary: true,
                                    StatusCodes.Status502BadGateway,
                                    "limit_exceeded",
                                    "The transformed response exceeded the size limit.")
                                .ConfigureAwait(false);
                            return;
                        }

                        if (!started)
                        {
                            response.StatusCode = StatusCodes.Status200OK;
                            AppProxyHeaders.ApplyEventStreamHeaders(response);
                            state.Status = StatusCodes.Status200OK;
                            await StartResponseAsync(state, response).ConfigureAwait(false);
                            started = true;
                        }

                        await WriteClientChunkAsync(state, response, outputData.FormattedBytes)
                            .ConfigureAwait(false);
                        state.ResponseBytes += outputData.FormattedBytes.Length;
                        nextHeartbeat = timeProvider.GetUtcNow() + options.HeartbeatInterval;
                    }

                    if (outputData.Done)
                    {
                        if (!started)
                        {
                            response.StatusCode = StatusCodes.Status200OK;
                            AppProxyHeaders.ApplyEventStreamHeaders(response);
                            state.Status = StatusCodes.Status200OK;
                            await StartResponseAsync(state, response).ConfigureAwait(false);
                        }
                        else
                        {
                            state.Status = response.StatusCode;
                        }

                        state.UpstreamCts.Cancel();
                        return;
                    }
                }
            }
        }
        catch (ClientWriteException ex)
        {
            state.UpstreamCts.Cancel();
            state.ErrorCode = ex.ErrorCode;
            state.Status = ex.ErrorCode == "client_disconnected" ? 499 : StatusCodes.Status504GatewayTimeout;
            state.LogLevel = ex.ErrorCode == "client_disconnected" ? AppLogLevel.Info : AppLogLevel.Warn;
        }
        catch (OperationCanceledException)
        {
            await HandleCancellationAsync(state, isEventStream: true, started, atBoundary: true)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            state.UpstreamCts.Cancel();
            await HandleStreamErrorAsync(
                    state,
                    isEventStream: true,
                    started,
                    atBoundary: true,
                    StatusCodes.Status502BadGateway,
                    "upstream_failed",
                    "The upstream stream failed.")
                .ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

}
