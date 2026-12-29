using Microsoft.AspNetCore.Routing;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects;

public sealed class InternalListApiKeysEndpoint(InternalProjectHelper helper, SystemStore systemStore, PlatformProductAccess products)
    : Endpoint<PageQuery, IResult>
{
    public override void Configure()
    {
        Get("/internal/projects/{projectId}/keys");
        AuthenticateInHandler();
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<ApiKeyListResponse>(StatusCodes.Status200OK);
    }

    public override ValueTask<IResult> HandleAsync(PageQuery request, CancellationToken cancellationToken) =>
        helper.WithPeerAsync(
            HttpContext,
            token => helper.WithProjectOwnerAsync(
                AuthHttp.RouteValue(HttpContext, "projectId"),
                (project, _, ct) => ListAsync(project.Id, request, ct),
                token),
            cancellationToken);

    private async ValueTask<IResult> ListAsync(string projectId, PageQuery request, CancellationToken cancellationToken) =>
        CursorPagination.Parse(request) switch
        {
            PageRequestInvalid invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message),
            PageRequest page => await systemStore.ListApiKeysAsync(projectId, page, cancellationToken) switch
            {
                ItemPage<ApiKeyInfo> items => Results.Json(new ApiKeyListResponse(await products.ShownAsync(projectId, items.Items, cancellationToken), items.NextCursor), ServerJson.Options),
                SystemStorageError failure => InternalOAuthHelper.StorageError(failure),
            },
        };
}

public sealed class InternalCreateApiKeyEndpoint(InternalProjectHelper helper, SystemStore systemStore, AuditStore audit, FleetKeyAccess fleet, PlatformProductAccess products)
    : Endpoint<CreateApiKeyRequest, IResult>
{
    public override void Configure()
    {
        Post("/internal/projects/{projectId}/keys");
        AuthenticateInHandler();
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<CreatedApiKeyResponse>(StatusCodes.Status201Created);
    }

    public override ValueTask<IResult> HandleAsync(CreateApiKeyRequest request, CancellationToken cancellationToken) =>
        helper.WithPeerAsync(
            HttpContext,
            token => helper.WithProjectOwnerAsync(
                AuthHttp.RouteValue(HttpContext, "projectId"),
                (project, _, ct) => CreateAsync(project, request, ct),
                token),
            cancellationToken);

    private async ValueTask<IResult> CreateAsync(ProjectInfo project, CreateApiKeyRequest request, CancellationToken cancellationToken)
    {
        if (project.IsPlatform)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "platform_owner_only", "Platform access cannot be delegated.");
        }

        var author = InternalOAuthHelper.Operator(HttpContext);
        if (ApiKeyScopePolicy.RequestsAppUpgrade(request.Scopes) && await fleet.CheckAppUpgradeAsync(HttpContext) is { } blocked)
        {
            return blocked;
        }

        var res = await systemStore.CreateApiKeyAsync(project.Id, request, author, fleet.TenantLimits, await products.HasFunctionsAsync(project.Id, cancellationToken), cancellationToken);
        return res switch
        {
            CreatedApiKeyResponse created => await audit.RecordedOperatorAsync(
                HttpContext,
                Results.Json(created, ServerJson.Options, statusCode: StatusCodes.Status201Created),
                project.Id,
                AuditActions.ApiKeyCreated,
                AuditTargets.ApiKey,
                created.Key.Id,
                author.Actor),
            SystemValidation invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message),
            KeyLimitsUnavailable unavailable => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, FleetKeyAccess.UnavailableCode, unavailable.Message),
            SystemStorageError failure => InternalOAuthHelper.StorageError(failure),
        };
    }
}

public sealed class InternalRevokeApiKeyEndpoint(InternalProjectHelper helper, SystemStore systemStore, AuditStore audit)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/internal/projects/{projectId}/keys/{keyId}");
        AuthenticateInHandler();
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<DeletedResponse>(StatusCodes.Status200OK);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        helper.WithPeerAsync(
            HttpContext,
            token => helper.WithProjectOwnerAsync(
                AuthHttp.RouteValue(HttpContext, "projectId"),
                (project, _, ct) => RevokeAsync(project.Id, AuthHttp.RouteValue(HttpContext, "keyId"), ct),
                token),
            cancellationToken);

    private async ValueTask<IResult> RevokeAsync(string projectId, string keyId, CancellationToken cancellationToken)
    {
        var author = InternalOAuthHelper.Operator(HttpContext);
        var res = await systemStore.RevokeApiKeyAsync(projectId, keyId, cancellationToken);
        return res switch
        {
            ApiKeyRevoked => await audit.RecordedOperatorAsync(
                HttpContext,
                Results.Json(new DeletedResponse(keyId), ServerJson.Options),
                projectId,
                AuditActions.ApiKeyRevoked,
                AuditTargets.ApiKey,
                keyId,
                author.Actor),
            SystemNotFound missing => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "key_not_found", missing.Message),
            SystemStorageError failure => InternalOAuthHelper.StorageError(failure),
        };
    }
}
