using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using TerraScale.Endpoints;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Edge.Cache;

public sealed class PurgeAppCacheEndpoint(
    RequestAuth auth,
    AuditStore audit,
    AppService? apps = null,
    AppResponseCache? cache = null)
    : Endpoint<PurgeCacheRequest, IResult>
{
    public const string RoutePath = "/projects/{projectId}/apps/{app}/cache/purge";
    public const string AuditAction = "app_cache.purged";

    public override void Configure()
    {
        Post(RoutePath);
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Purge app response cache");
        Description("Drops cached public responses matching the provided tags or paths across all servers.");
        Produces<PurgeCacheResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(PurgeCacheRequest request, CancellationToken cancellationToken)
    {
        if (apps is null || cache is null)
        {
            return AppEndpointSupport.Disabled();
        }

        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken).ConfigureAwait(false);
        if (access is not AuthorizedProjectAccess granted)
        {
            return access switch
            {
                AccessDenied denied => AppEndpointSupport.Denied(denied),
                AuthorizedProjectAccess => AppEndpointSupport.Error(HostingError.Storage()),
            };
        }

        var key = new AppKey(granted.Project.Id, DatabaseAccess.RouteValue(HttpContext, "app"));
        return await apps.GetAsync(key, cancellationToken).ConfigureAwait(false) switch
        {
            HostedAppInfo => await PurgeAsync(cache, key, request).ConfigureAwait(false),
            HostingError error => AppEndpointSupport.Error(error),
        };
    }

    private async ValueTask<IResult> PurgeAsync(AppResponseCache target, AppKey key, PurgeCacheRequest request) =>
        target.Purge(key, request.Tags, request.Paths) switch
        {
            AppCachePurged purged => await audit.RecordedAsync(
                HttpContext,
                Results.Json(new PurgeCacheResponse(purged.Entries, purged.Tags, purged.Paths, "accepted"), ServerJson.Options),
                key.ProjectId,
                AuditAction,
                AuditTargets.App,
                key.Name).ConfigureAwait(false),
            AppCachePurgeRejected rejected => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, rejected.Code, rejected.Message),
        };
}

public sealed class AppCacheRelayEndpoint(PeerAuth auth, AppCacheRelay? relay = null, AppCacheOptions? options = null)
    : EndpointWithoutRequest<IResult>
{
    internal const string Path = "internal/hosting/cache/purge";

    private readonly AppCacheOptions _options = options ?? new AppCacheOptions();

    public override void Configure()
    {
        Post("/" + Path);
        AuthenticateInHandler();
        Tags("App hosting");
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<CachePurgeRelayResponse>(StatusCodes.Status200OK);
        Produces<ReplicationError>(StatusCodes.Status401Unauthorized);
        Produces<ReplicationError>(StatusCodes.Status403Forbidden);
        Produces<ReplicationError>(StatusCodes.Status413PayloadTooLarge);
        Produces<ReplicationError>(StatusCodes.Status400BadRequest);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        auth.Verify(HttpContext) switch
        {
            PeerUnauthorized denied => ValueTask.FromResult(PeerAuth.UnauthorizedResult(denied)),
            PeerRefused refused => ValueTask.FromResult(PeerAuth.RefusedResult(refused)),
            PeerAuthorized => relay is null ? ValueTask.FromResult(AppEndpointSupport.Disabled()) : AcceptAsync(relay, cancellationToken),
        };

    private async ValueTask<IResult> AcceptAsync(AppCacheRelay activeRelay, CancellationToken cancellationToken)
    {
        if (HttpContext.Request.ContentLength is { } length && length > _options.MaxInboundBodyBytes)
        {
            return PeerAuth.ErrorResult(StatusCodes.Status413PayloadTooLarge, "payload_too_large", "The cache purge batch exceeds the size limit.");
        }

        return await AppCachePurgeWireValidation.ReadBoundedAsync(HttpContext.Request.Body, _options.MaxInboundBodyBytes, cancellationToken).ConfigureAwait(false) switch
        {
            AppCacheBodyTooLarge => PeerAuth.ErrorResult(StatusCodes.Status413PayloadTooLarge, "payload_too_large", "The cache purge batch exceeds the size limit."),
            AppCacheBodyBytes body => await ProcessAsync(activeRelay, body.Data, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> ProcessAsync(AppCacheRelay activeRelay, byte[] bytes, CancellationToken cancellationToken)
    {
        CachePurgeRelayRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<CachePurgeRelayRequest>(bytes, ServerJson.Options);
        }
        catch (JsonException)
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_request", "Invalid cache purge relay JSON payload.");
        }

        if (AppCachePurgeWireValidation.ValidateRelayRequest(request, _options) is { } validationError)
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_request", validationError);
        }

        var headerNode = HttpContext.Request.Headers[PeerAuth.NodeHeaderName].ToString();
        if (headerNode.Length > 0 && !string.Equals(headerNode, request!.OriginNode, StringComparison.Ordinal))
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_request", "The peer node header does not match originNode.");
        }

        var response = await activeRelay.ReceiveBatchAsync(headerNode, request!, cancellationToken).ConfigureAwait(false);
        return Results.Json(response, ServerJson.Options);
    }
}
