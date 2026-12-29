using System.Net.WebSockets;
using Microsoft.AspNetCore.Http.Features;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Realtime;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Channels;

public sealed class ChannelSocketEndpoint(
    DatabaseAccess dbAccess,
    RequestAuth auth,
    ServerConfig config,
    TimeProvider time,
    ILogger<ChannelSocketEndpoint> logger,
    ChannelHub? hub = null,
    RealtimeAdmission? admission = null) : EndpointWithoutRequest<IResult>
{
    private const ApiKeyScopes RequiredScopes = ApiKeyScopes.LiveRead | ApiKeyScopes.DbWrite;

    public override void Configure()
    {
        Get("/projects/{projectId}/databases/{database}/channels/socket");
        Alias("/databases/{database}/channels/socket");
        AuthenticateInHandler();
        Metadata(ChannelsRoute.Instance);
        Tags("Channels");
        Summary("Open channel socket");
        Description("Upgrades to a WebSocket that multiplexes channel subscriptions, broadcasts and presence. Authenticate with an Authorization header or a same-origin session cookie. Requires the live read and database write scopes for API keys. Messages are JSON text frames of at most 64 KiB.");
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (hub is null)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "not_found", "The requested resource was not found.");
        }

        if (!HttpContext.WebSockets.IsWebSocketRequest)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "websocket_required", "This endpoint only accepts WebSocket upgrade requests.");
        }

        if (CookieBlocked(HttpContext) is { } blocked)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "csrf_blocked", blocked.Reason);
        }

        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => ChannelEndpointSupport.Denied(denied),
            AuthorizedDatabase database => await OpenAsync(database, hub, cancellationToken),
        };
    }

    private async ValueTask<IResult> OpenAsync(AuthorizedDatabase database, ChannelHub channelHub, CancellationToken cancellationToken)
    {
        if (await CheckScopesAsync(HttpContext, cancellationToken) is { } scopeDenied)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, scopeDenied.Code, scopeDenied.Message);
        }

        var holder = new ChannelLeaseHolder();
        RealtimeLease? lease = null;
        if (admission is not null)
        {
            var identity = await RealtimeEndpointSupport.IdentifyAsync(auth, HttpContext, database.Project.Id, database.Database.Id, cancellationToken);
            switch (admission.TryAcquire(identity, holder.Terminate, holder.Reauthorize))
            {
                case RealtimeCapacityExceeded full:
                    return RealtimeEndpointSupport.CapacityExceeded(full);
                case RealtimeLease acquired:
                    lease = acquired;
                    break;
            }
        }

        if (!channelHub.TryAcquireConnection())
        {
            lease?.Dispose();
            return new ApiServiceUnavailable("The channel connection limit on this node is exhausted.", "channel_capacity_exceeded", RealtimeAdmission.CapacityRetryAfter);
        }

        var context = HttpContext;
        return new ChannelSocketResult(async () =>
        {
            try
            {
                if (HttpProtocol.IsHttp11(context.Request.Protocol)
                    && context.Features.Get<IHttpUpgradeFeature>() is { IsUpgradableRequest: true } upgrade
                    && ChannelWebSocketWire.TryCreateAcceptKey(context.Request.Headers.SecWebSocketKey, out var acceptKey))
                {
                    context.Response.StatusCode = StatusCodes.Status101SwitchingProtocols;
                    context.Response.Headers.Connection = "Upgrade";
                    context.Response.Headers.Upgrade = "websocket";
                    context.Response.Headers.SecWebSocketAccept = acceptKey;
                    await using var stream = await upgrade.UpgradeAsync();
                    using var connection = new ChannelConnection(stream, context.Abort, channelHub, ChannelEndpointSupport.Scope(database), ct => ReauthorizeAsync(context, ct), time, logger);
                    holder.Attach(connection);
                    await connection.RunAsync(context.RequestAborted);
                }
                else
                {
                    using var socket = await context.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext
                    {
                        KeepAliveInterval = channelHub.Config.KeepAliveInterval,
                        KeepAliveTimeout = channelHub.Config.KeepAliveTimeout,
                    });
                    using var connection = new ChannelConnection(socket, channelHub, ChannelEndpointSupport.Scope(database), ct => ReauthorizeAsync(context, ct), time, logger);
                    holder.Attach(connection);
                    await connection.RunAsync(context.RequestAborted);
                }
            }
            finally
            {
                lease?.Dispose();
                channelHub.ReleaseConnection();
            }
        });
    }

    private CsrfBlocked? CookieBlocked(HttpContext context)
    {
        if (RequestAuth.ExtractBearerToken(context) is not null
            || !context.Request.Cookies.TryGetValue(RequestAuth.SessionCookieName, out var cookie)
            || cookie is not { Length: > 0 })
        {
            return null;
        }

        var csrf = new CookieCsrfMiddleware(static _ => Task.CompletedTask, config);
        return csrf.Evaluate(context.Request) switch
        {
            CsrfBlocked blocked => blocked,
            CsrfTrusted => null,
        };
    }

    private async ValueTask<ChannelCloseReason?> CheckScopesAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var caller = await auth.ResolveCallerAsync(context, cancellationToken);
        return caller switch
        {
            AuthenticatedApiKey key when (key.Scopes & RequiredScopes) != RequiredScopes => new ChannelCloseReason(
                WebSocketCloseStatus.PolicyViolation,
                "insufficient_scope",
                "Channel sockets require an API key with the live read and database write scopes."),
            UnauthorizedCaller => new ChannelCloseReason(WebSocketCloseStatus.PolicyViolation, "unauthorized", "Authentication is required."),
            AuthenticatedUser or AuthenticatedApiKey => null,
        };
    }

    private async ValueTask<ChannelCloseReason?> ReauthorizeAsync(HttpContext context, CancellationToken cancellationToken)
    {
        RequestAuth.InvalidateCallerCache(context);
        var access = await dbAccess.AuthorizeAsync(context, cancellationToken);
        if (access is AccessDenied denied)
        {
            return RealtimeEndpointSupport.StillAuthorized(denied)
                ? null
                : new ChannelCloseReason(WebSocketCloseStatus.PolicyViolation, denied.Error.Code, denied.Error.Message);
        }

        return await CheckScopesAsync(context, cancellationToken);
    }
}

public sealed class ChannelLeaseHolder
{
    private readonly Lock _lock = new();
    private ChannelConnection? _connection;
    private ChannelCloseReason? _pending;

    public void Attach(ChannelConnection connection)
    {
        ChannelCloseReason? pending;
        lock (_lock)
        {
            _connection = connection;
            pending = _pending;
        }

        if (pending is not null)
        {
            connection.Terminate(pending);
        }
    }

    public void Terminate(string eventType, string reason)
    {
        var close = new ChannelCloseReason(
            eventType == RealtimeEventTypes.Shutdown ? WebSocketCloseStatus.EndpointUnavailable : WebSocketCloseStatus.PolicyViolation,
            reason,
            $"The connection was closed: {reason}.");
        ChannelConnection? connection;
        lock (_lock)
        {
            connection = _connection;
            _pending ??= close;
        }

        connection?.Terminate(close);
    }

    public void Reauthorize()
    {
        ChannelConnection? connection;
        lock (_lock)
        {
            connection = _connection;
        }

        connection?.RequestReauthorize();
    }
}

public sealed class ChannelSocketResult(Func<Task> run) : IResult
{
    public Task ExecuteAsync(HttpContext httpContext) => run();
}
