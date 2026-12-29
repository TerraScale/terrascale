using System.Buffers;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Edge.Proxy;

internal sealed partial class AppProxyDirective
{
    private async ValueTask PipeAsync(ProxyRunState state)
    {
        var upstream = state.Upstream;
        var response = state.Request.Http.Response;
        var isEventStream = AppProxyHeaders.IsEventStream(upstream);
        var boundary = default(SseBoundaryTracker);
        var buffer = ArrayPool<byte>.Shared.Rent(options.ReadBufferBytes);
        var started = false;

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
                    await HandleCancellationAsync(state, isEventStream, started, boundary.IsAtBoundary)
                        .ConfigureAwait(false);
                    return;
                }

                if (timeProvider.GetUtcNow() >= nextAccessCheck)
                {
                    if (!await RecheckAccessAsync(state, isEventStream, started, boundary.IsAtBoundary)
                            .ConfigureAwait(false))
                    {
                        return;
                    }

                    nextAccessCheck = timeProvider.GetUtcNow() + options.AccessCheckInterval;
                }

                int read;
                if (isEventStream)
                {
                    var readResult = await ReadWithTimersAsync(
                            stream,
                            buffer,
                            state,
                            idleDeadline,
                            nextHeartbeat,
                            nextAccessCheck,
                            () => boundary.IsAtBoundary,
                            async () =>
                            {
                                if (!started)
                                {
                                    AppProxyHeaders.ApplyPassThrough(response, upstream, isEventStream: true);
                                    state.Status = response.StatusCode;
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
                                isEventStream,
                                started,
                                boundary.IsAtBoundary,
                                StatusCodes.Status504GatewayTimeout,
                                "timeout",
                                "The upstream stream timed out.")
                            .ConfigureAwait(false);
                        return;
                    }

                    if (readResult.Outcome is ReadOutcomeKind.Cancelled)
                    {
                        await HandleCancellationAsync(state, isEventStream, started, boundary.IsAtBoundary)
                            .ConfigureAwait(false);
                        return;
                    }

                    if (readResult.Outcome is ReadOutcomeKind.AccessDenied)
                    {
                        await HandleStreamErrorAsync(
                                state,
                                isEventStream,
                                started,
                                boundary.IsAtBoundary,
                                StatusCodes.Status403Forbidden,
                                "forbidden",
                                "Access to the stream was revoked.")
                            .ConfigureAwait(false);
                        return;
                    }

                    read = readResult.BytesRead;
                }
                else
                {
                    using var idleCts = new CancellationTokenSource(state.Parsed.IdleTimeout, timeProvider);
                    using var readCts = CancellationTokenSource.CreateLinkedTokenSource(
                        state.UpstreamCts.Token,
                        idleCts.Token);
                    try
                    {
                        read = await stream.ReadAsync(buffer, readCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (idleCts.IsCancellationRequested && !state.UpstreamCts.IsCancellationRequested)
                    {
                        await HandleStreamErrorAsync(
                                state,
                                isEventStream: false,
                                started,
                                atBoundary: true,
                                StatusCodes.Status504GatewayTimeout,
                                "timeout",
                                "The upstream stream timed out.")
                            .ConfigureAwait(false);
                        return;
                    }
                    catch (OperationCanceledException)
                    {
                        await HandleCancellationAsync(state, isEventStream: false, started, atBoundary: true)
                            .ConfigureAwait(false);
                        return;
                    }

                    idleDeadline = timeProvider.GetUtcNow() + state.Parsed.IdleTimeout;
                }

                if (read == 0)
                {
                    if (!started)
                    {
                        AppProxyHeaders.ApplyPassThrough(response, upstream, isEventStream);
                        state.Status = response.StatusCode;
                        await StartResponseAsync(state, response).ConfigureAwait(false);
                    }
                    else
                    {
                        state.Status = response.StatusCode;
                    }

                    return;
                }

                if (state.ResponseBytes + read > options.MaxResponseBytes)
                {
                    state.UpstreamCts.Cancel();
                    await HandleStreamErrorAsync(
                            state,
                            isEventStream,
                            started,
                            boundary.IsAtBoundary,
                            StatusCodes.Status502BadGateway,
                            "limit_exceeded",
                            "The upstream response exceeded the size limit.")
                        .ConfigureAwait(false);
                    return;
                }

                if (!started)
                {
                    AppProxyHeaders.ApplyPassThrough(response, upstream, isEventStream);
                    state.Status = response.StatusCode;
                    await StartResponseAsync(state, response).ConfigureAwait(false);
                    started = true;
                }

                var chunk = buffer.AsMemory(0, read);
                if (isEventStream)
                {
                    boundary.Advance(chunk.Span);
                    nextHeartbeat = timeProvider.GetUtcNow() + options.HeartbeatInterval;
                }

                await WriteClientChunkAsync(state, response, chunk).ConfigureAwait(false);
                state.ResponseBytes += read;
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
            await HandleCancellationAsync(state, isEventStream, started, boundary.IsAtBoundary)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            state.UpstreamCts.Cancel();
            await HandleStreamErrorAsync(
                    state,
                    isEventStream,
                    started,
                    boundary.IsAtBoundary,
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
