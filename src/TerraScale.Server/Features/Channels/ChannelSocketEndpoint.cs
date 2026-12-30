using System.Net.WebSockets;
using Microsoft.AspNetCore.Http.Features;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Billing;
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
    RealtimeAdmission? admission = null,
    BillingStore? billing = null) : EndpointWithoutRequest<IResult>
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

        if (!string.Equals(HttpContext.Request.Headers.SecWebSocketVersion.ToString(), "13", StringComparison.Ordinal)
            || !ChannelWebSocketWire.TryCreateAcceptKey(HttpContext.Request.Headers.SecWebSocketKey, out var acceptKey))
        {
            hub.RecordProjectError(null, ChannelCloseCodes.ProtocolError);
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_upgrade", "A valid RFC 6455 WebSocket upgrade request (version 13) is required.");
        }

        if (CookieBlocked(HttpContext) is { } blocked)
        {
            hub.RecordProjectError(null, "origin_rejected");
            return RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "csrf_blocked", blocked.Reason);
        }

        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => ChannelEndpointSupport.Denied(denied),
            AuthorizedDatabase database => await OpenAsync(database, hub, acceptKey, cancellationToken),
        };
    }

    private async ValueTask<IResult> OpenAsync(AuthorizedDatabase database, ChannelHub channelHub, string acceptKey, CancellationToken cancellationToken)
    {
        if (await CheckScopesAsync(HttpContext, cancellationToken) is { } scopeDenied)
        {
            channelHub.RecordProjectError(ChannelEndpointSupport.Scope(database), scopeDenied.Code);
            return RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, scopeDenied.Code, scopeDenied.Message);
        }

        var identity = await RealtimeEndpointSupport.IdentifyAsync(auth, HttpContext, database.Project.Id, database.Database.Id, cancellationToken);
        var caller = await auth.ResolveCallerAsync(HttpContext, cancellationToken);
        var clientIp = LocalRateLimiter.ClientKey(HttpContext.Connection.RemoteIpAddress);
        var channelCallerKey = caller switch
        {
            AuthenticatedApiKey { TokenTenantId: { } tenantId } token => $"k:{token.KeyId}:t:{tenantId}:ip:{clientIp}",
            AuthenticatedApiKey key => $"k:{key.KeyId}:ip:{clientIp}",
            AuthenticatedUser user => $"u:{user.UserId}",
            UnauthorizedCaller => identity.Caller,
        };
        var planSlug = ResolvePlanSlug(database.Project.OwnerId, database.Project.Id);
        return channelHub.TryAcquire(database.Project.Id, channelCallerKey, planSlug) switch
        {
            ChannelAdmissionRefused refused => new ApiServiceUnavailable(refused.Message, refused.Code, refused.RetryAfter),
            ChannelConnectionHandle acquired => OpenWithHandle(database, channelHub, identity, acquired, acceptKey),
        };
    }

    private IResult OpenWithHandle(
        AuthorizedDatabase database,
        ChannelHub channelHub,
        RealtimeSubscriberIdentity identity,
        ChannelConnectionHandle channelHandle,
        string acceptKey)
    {

        var holder = new ChannelLeaseHolder();
        RealtimeLease? lease = null;
        if (admission is not null)
        {
            switch (admission.RegisterWatcher(identity, holder.Terminate, holder.Reauthorize))
            {
                case RealtimeCapacityExceeded full:
                    channelHub.Release(channelHandle);
                    return RealtimeEndpointSupport.CapacityExceeded(full);
                case RealtimeLease acquired:
                    lease = acquired;
                    break;
            }
        }

        var context = HttpContext;
        var scope = ChannelEndpointSupport.Scope(database);
        var ownerId = database.Project.OwnerId;
        return new ChannelSocketResult(async () =>
        {
            try
            {
                if (HttpProtocol.IsHttp11(context.Request.Protocol)
                    && context.Features.Get<IHttpUpgradeFeature>() is { IsUpgradableRequest: true } upgrade)
                {
                    context.Response.StatusCode = StatusCodes.Status101SwitchingProtocols;
                    context.Response.Headers.Connection = "Upgrade";
                    context.Response.Headers.Upgrade = "websocket";
                    context.Response.Headers.SecWebSocketAccept = acceptKey;
                    await using var stream = await upgrade.UpgradeAsync();
                    using var connection = new ChannelConnection(stream, context.Abort, channelHub, scope, ct => ReauthorizeAsync(context, ownerId, scope, ct), time, logger, channelHandle.CallerKey);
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
                    using var connection = new ChannelConnection(socket, channelHub, scope, ct => ReauthorizeAsync(context, ownerId, scope, ct), time, logger, channelHandle.CallerKey);
                    holder.Attach(connection);
                    await connection.RunAsync(context.RequestAborted);
                }
            }
            finally
            {
                lease?.Dispose();
                channelHub.Release(channelHandle);
            }
        });
    }

    private string ResolvePlanSlug(string ownerId, string projectId)
    {
        if (PlatformIdentity.IsPlatformProject(projectId))
        {
            return BillingStore.PlatformPlanSlug;
        }

        if (billing is not null && billing.TryGetCachedMonthlyRequestQuota(ownerId, projectId, out var quota))
        {
            return quota switch
            {
                QuotaAvailable available => available.PlanSlug,
                PlanLimitExceeded exceeded => exceeded.PlanSlug,
                BillingStorageError => "free",
            };
        }

        return "pro";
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
                ChannelCloseCodes.InsufficientScope,
                "Channel sockets require an API key with the live read and database write scopes."),
            UnauthorizedCaller => new ChannelCloseReason(WebSocketCloseStatus.PolicyViolation, ChannelCloseCodes.Unauthorized, "Authentication is required."),
            AuthenticatedUser or AuthenticatedApiKey => null,
        };
    }

    private async ValueTask<ChannelCloseReason?> ReauthorizeAsync(HttpContext context, string ownerId, ChannelScope scope, CancellationToken cancellationToken)
    {
        RequestAuth.InvalidateCallerCache(context);
        var access = await dbAccess.AuthorizeAsync(context, cancellationToken);
        if (access is AccessDenied denied)
        {
            return RealtimeEndpointSupport.StillAuthorized(denied)
                ? null
                : new ChannelCloseReason(WebSocketCloseStatus.PolicyViolation, denied.Error.Code, denied.Error.Message);
        }

        if (await CheckScopesAsync(context, cancellationToken) is { } scopeDenied)
        {
            return scopeDenied;
        }

        if (billing is not null
            && !PlatformIdentity.IsPlatformProject(scope.ProjectId)
            && billing.TryGetCachedMonthlyRequestQuota(ownerId, scope.ProjectId, out var quota)
            && quota is PlanLimitExceeded)
        {
            hub?.RecordProjectError(scope, ChannelCloseCodes.QuotaExceeded);
            return new ChannelCloseReason(
                WebSocketCloseStatus.PolicyViolation,
                ChannelCloseCodes.QuotaExceeded,
                "The monthly operation allowance for this plan has been reached.");
        }

        return null;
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
            if (pending.Code == ChannelCloseCodes.ServerShuttingDown)
            {
                connection.BeginGracefulShutdown(1_500 + Random.Shared.Next(0, 7_000));
            }
            else
            {
                connection.Terminate(pending);
            }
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

        if (connection is null)
        {
            return;
        }

        if (eventType == RealtimeEventTypes.Shutdown)
        {
            connection.BeginGracefulShutdown(1_500 + Random.Shared.Next(0, 7_000));
        }
        else
        {
            connection.Terminate(close);
        }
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
