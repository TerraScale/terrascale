using System.Net.WebSockets;
using TerraScale.Endpoints;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Observe.Errors;
using TerraScale.Server.Features.Hosting.Rooms;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Edge.Sockets;

internal sealed class AppSocketsStage(
    IAppEdgeInvoker invoker,
    AppRooms rooms,
    AppSocketHub hub,
    TimeProvider timeProvider,
    ErrorSink? errorSink = null) : IAppEdgeStage
{
    public int Order => 30;

    public async ValueTask<bool> TryHandleAsync(AppEdgeRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var http = request.Http;
        if (!http.WebSockets.IsWebSocketRequest)
        {
            if (!IsWebSocketUpgradeAttempt(http.Request))
            {
                return false;
            }

            await WriteUpgradeErrorAsync(http, cancellationToken).ConfigureAwait(false);
            return true;
        }

        if (AppRoomScope.IsTenancyRequired(request.Manifest) && request.Tenant is null)
        {
            await WriteErrorAsync(http, StatusCodes.Status404NotFound, "tenant_not_found", "The requested tenant was not found.", cancellationToken).ConfigureAwait(false);
            return true;
        }

        var originRejection = AppSocketProtocol.CheckOrigin(request) switch
        {
            OriginCheckAllowed => (string?)null,
            OriginCheckRejected rejected => rejected.Reason,
        };
        if (originRejection is not null)
        {
            hub.Metrics.OriginRejected();
            await WriteErrorAsync(http, StatusCodes.Status403Forbidden, "socket_origin_forbidden", originRejection, cancellationToken).ConfigureAwait(false);
            return true;
        }

        var addressKey = LocalRateLimiter.ClientKey(http.Connection.RemoteIpAddress);
        var admission = hub.TryAcquire(request.Key, request.User?.Id, addressKey) switch
        {
            SocketLeaseGranted granted => (Lease: (AppSocketLease?)granted.Lease, Rejected: (SocketLeaseRejected?)null),
            SocketLeaseRejected rejected => (null, rejected),
        };
        if (admission.Lease is null)
        {
            await WriteLimitErrorAsync(http, admission.Rejected!.Value, cancellationToken).ConfigureAwait(false);
            return true;
        }

        using (admission.Lease)
        {
            var meta = invoker.Describe(request);
            var connectResult = await invoker.InvokeAsync(
                request,
                AppTrigger.Socket,
                new AppCall("on_ws_connect", meta),
                cancellationToken).ConfigureAwait(false);

            var connectOutput = connectResult switch
            {
                AppCallOutput output => output,
                HostingError => null,
            };
            if (connectOutput is null)
            {
                hub.Metrics.ConnectRefused();
                await invoker.RespondAsync(request, connectResult, cancellationToken).ConfigureAwait(false);
                return true;
            }

            var parsedDirective = AppSocketProtocol.ParseConnectDirective(
                connectOutput,
                request.Manifest,
                request.Tenant,
                http.WebSockets.WebSocketRequestedProtocols,
                hub.Options) switch
            {
                SocketDirectiveAccepted accepted => (Accepted: (SocketDirectiveAccepted?)accepted, InvalidReason: (string?)null),
                SocketDirectivePassThrough => (null, null),
                SocketDirectiveInvalid invalid => (null, invalid.Reason),
            };
            if (parsedDirective.Accepted is null)
            {
                hub.Metrics.ConnectRefused();
                if (request.Key.Preview is null && parsedDirective.InvalidReason is { } reason)
                {
                    errorSink?.Capture(new ErrorCapture(
                        Key: request.Key,
                        Version: request.Release.Release.Version,
                        Trigger: AppTrigger.Socket,
                        Type: "invalid_socket_directive",
                        Message: reason,
                        Source: ErrorSource.Auto,
                        Level: ErrorLevel.Error,
                        Method: "SOCKET",
                        RoutePath: request.Path,
                        Status: StatusCodes.Status502BadGateway,
                        ErrorCode: "invalid_socket_directive",
                        TenantId: request.Tenant?.Id,
                        UserId: request.User?.Id,
                        RequestId: AppEdgeHeaders.EnsureRequestId(http),
                        TraceId: AppEdgeHeaders.ResolveTraceId(http),
                        ErrorsEnabled: request.Manifest.Observability?.Errors ?? true));
                    await WriteErrorAsync(http, StatusCodes.Status502BadGateway, "invalid_socket_directive", reason, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await invoker.RespondAsync(request, connectResult, cancellationToken).ConfigureAwait(false);
                }

                return true;
            }

            var directive = parsedDirective.Accepted;
            using var connection = new AppSocketConnection(request, invoker, rooms, hub, timeProvider, directive.State, request.Key.Preview is null ? errorSink : null);
            if (!connection.TryJoinInitialRooms(directive.Rooms))
            {
                hub.Metrics.ConnectRefused();
                http.Response.Headers.RetryAfter = "5";
                await WriteErrorAsync(http, StatusCodes.Status503ServiceUnavailable, "room_limit_exceeded", "Could not join initial rooms.", cancellationToken).ConfigureAwait(false);
                return true;
            }

            if (!hub.Register(connection))
            {
                connection.LeaveAllRooms();
                http.Response.Headers.RetryAfter = "5";
                await WriteErrorAsync(http, StatusCodes.Status503ServiceUnavailable, "server_shutting_down", "The server is shutting down.", cancellationToken).ConfigureAwait(false);
                return true;
            }

            try
            {
                var acceptContext = new WebSocketAcceptContext
                {
                    SubProtocol = directive.SubProtocol,
                    DangerousEnableCompression = false,
                    KeepAliveInterval = hub.Options.PingInterval,
                    KeepAliveTimeout = hub.Options.PongTimeout,
                };
                using var socket = await http.WebSockets.AcceptWebSocketAsync(acceptContext).ConfigureAwait(false);
                await connection.RunAsync(socket, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or WebSocketException or InvalidOperationException)
            {
                hub.Unregister(connection);
                connection.LeaveAllRooms();
            }

            return true;
        }
    }

    private static bool IsWebSocketUpgradeAttempt(HttpRequest request)
    {
        var upgrade = request.Headers.Upgrade;
        if (upgrade.Count == 0)
        {
            return false;
        }

        for (var i = 0; i < upgrade.Count; i++)
        {
            if (upgrade[i] is { } value && value.Contains("websocket", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static async ValueTask WriteUpgradeErrorAsync(HttpContext http, CancellationToken cancellationToken)
    {
        var version = http.Request.Headers["Sec-WebSocket-Version"].ToString();
        if (version.Length > 0 && !string.Equals(version, "13", StringComparison.Ordinal))
        {
            http.Response.Headers["Sec-WebSocket-Version"] = "13";
            await WriteErrorAsync(
                http,
                StatusCodes.Status426UpgradeRequired,
                "unsupported_websocket_version",
                "WebSocket version 13 is required.",
                cancellationToken).ConfigureAwait(false);
            return;
        }

        await WriteErrorAsync(
            http,
            StatusCodes.Status400BadRequest,
            "invalid_websocket_upgrade",
            "Malformed WebSocket upgrade request.",
            cancellationToken).ConfigureAwait(false);
    }

    private static ValueTask WriteLimitErrorAsync(
        HttpContext http,
        SocketLeaseRejected rejected,
        CancellationToken cancellationToken)
    {
        http.Response.Headers.RetryAfter = "5";
        var (status, code, message) = rejected.Scope switch
        {
            SocketLimitScope.ShuttingDown => (StatusCodes.Status503ServiceUnavailable, "server_shutting_down", "The server is shutting down."),
            SocketLimitScope.Server => (StatusCodes.Status503ServiceUnavailable, "socket_limit_exceeded", "The server WebSocket connection limit has been reached."),
            SocketLimitScope.App => (StatusCodes.Status429TooManyRequests, "socket_limit_exceeded", "The application WebSocket connection limit has been reached."),
            SocketLimitScope.User => (StatusCodes.Status429TooManyRequests, "socket_limit_exceeded", "The user WebSocket connection limit has been reached."),
            SocketLimitScope.Address => (StatusCodes.Status429TooManyRequests, "socket_limit_exceeded", "The address WebSocket connection limit has been reached."),
            _ => (StatusCodes.Status429TooManyRequests, "socket_limit_exceeded", "The WebSocket connection limit has been reached."),
        };
        return WriteErrorAsync(http, status, code, message, cancellationToken);
    }

    private static async ValueTask WriteErrorAsync(
        HttpContext http,
        int statusCode,
        string code,
        string message,
        CancellationToken cancellationToken)
    {
        if (http.Response.HasStarted)
        {
            return;
        }

        http.Response.Headers.CacheControl = "no-store";
        http.Response.StatusCode = statusCode;
        RequestErrorContext.SetCode(http, code);
        await http.Response.WriteAsJsonAsync(
            new ApiError(code, message, http.TraceIdentifier),
            ServerJson.Options,
            cancellationToken).ConfigureAwait(false);
    }
}
