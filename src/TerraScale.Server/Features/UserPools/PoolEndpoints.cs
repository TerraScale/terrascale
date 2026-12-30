using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Tenancy;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.UserPools;

public abstract class PoolEndpoint<TRequest, TResult> : Endpoint<TRequest, IResult>
    where TRequest : notnull
    where TResult : notnull
{
    protected const string Root = "/projects/{projectId}/user-pools/{pool}";
    protected const string UserRoute = Root + "/users/{userId}";
    protected const string ReadUsers = " Needs the scope auth:users:read or auth:users:write.";
    protected const string WriteUsers = " Needs the scope auth:users:write.";
    protected const string SignInScope = " Needs the scope auth:sign-in. Call it from your server, never from a browser or an app.";

    protected abstract ValueTask<PoolResult<TResult>> RunAsync(PoolContext pool, TRequest request, CancellationToken cancellationToken);

    protected void About(string summary, string description, UserPoolRoute? route = null)
    {
        AuthenticateInHandler();
        Tags("User pools");
        Summary(summary);
        Description(description);
        Metadata(route ?? new UserPoolRoute());
        Produces<TResult>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status429TooManyRequests);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    protected string Value(string name) => DatabaseAccess.RouteValue(HttpContext, name);

    public override async ValueTask<IResult> HandleAsync(TRequest request, CancellationToken cancellationToken)
    {
        if (HttpContext.Features.Get<PoolContext>() is not { } pool)
        {
            return RequestAuth.UnknownRouteResult();
        }

        return await RunAsync(pool, request, cancellationToken) switch
        {
            TResult result => Results.Json(result, ServerJson.Options),
            PoolError error => PoolHttp.Error(HttpContext, error),
        };
    }
}

public sealed record PoolPageQuery(string? Cursor = null, int Limit = 50, string? Email = null, string? Username = null, string? TenantId = null, string? UserId = null);

public sealed record PoolRevocationQuery(long? After = null, int WaitSeconds = 0);

public sealed record PoolDeleteQuery(string? Confirm = null);

public sealed record PoolNoInput;

public sealed class ListUserPoolsEndpoint(RequestAuth auth, SystemStore systemStore, UserPools pools) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/user-pools");
        AuthenticateInHandler();
        Tags("User pools");
        Summary("List user pools");
        Description("Lists the user pools of the project without their settings. Needs any auth:pools, auth:users or auth:sign-in scope.");
        Produces<UserPoolList>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var access = await auth.AuthorizeProjectAsync(HttpContext, DatabaseAccess.RouteValue(HttpContext, "projectId"), cancellationToken);
        if (access is not AuthorizedProjectAccess granted)
        {
            return access is AccessDenied denied ? RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message) : RequestAuth.UnknownRouteResult();
        }

        if (await auth.ResolveCallerAsync(HttpContext, cancellationToken) is AuthenticatedApiKey { ReachesProjectDatabases: false })
        {
            return Results.Json(new UserPoolList([]), ServerJson.Options);
        }

        return await systemStore.ListUserPoolDatabasesAsync(granted.Project.Id, cancellationToken) switch
        {
            ItemPage<DatabaseInfo> page => Results.Json(new UserPoolList([.. page.Items.Select(database => new UserPoolInfo(
                PoolNames.Pool(database.Name), database.ProjectId, pools.Issuer(database.ProjectId, PoolNames.Pool(database.Name)), database.Regions, database.CreatedAt))]), ServerJson.Options),
            SystemStorageError error => RequestAuth.StorageErrorResult(error.Message),
        };
    }
}

public sealed class SaveUserPoolEndpoint(UserPools pools, AuditStore audit) : PoolEndpoint<PoolSettingsInput, UserPoolInfo>
{
    public override void Configure()
    {
        Put(Root);
        About("Create or change a user pool",
            "Creates the pool when it does not exist, then changes the settings you send and keeps the others. Send ?regions=gru,fra to choose the regions of a new pool; they cannot change later. A pool counts as one database of the plan. Needs the scope auth:pools:manage.",
            new UserPoolRoute(Creates: true));
    }

    protected override async ValueTask<PoolResult<UserPoolInfo>> RunAsync(PoolContext pool, PoolSettingsInput request, CancellationToken cancellationToken)
    {
        var saved = await pools.UpdateSettingsAsync(pool, request, cancellationToken);
        return saved is UserPoolInfo
            ? await audit.RecordedAsync(HttpContext, saved, pool.ProjectId, AuditActions.UserPoolSaved, AuditTargets.UserPool, pool.Name)
            : saved;
    }
}

public sealed class DeleteUserPoolEndpoint(SystemStore systemStore, AuditStore audit) : PoolEndpoint<PoolDeleteQuery, PoolUserDeleted>
{
    public override void Configure()
    {
        Delete(Root);
        About("Delete a user pool", "Deletes the pool with all its users and sessions for good. Send ?confirm= with the name of the pool. Needs the scope auth:pools:manage.", new UserPoolRoute(OnOwner: false));
    }

    protected override async ValueTask<PoolResult<PoolUserDeleted>> RunAsync(PoolContext pool, PoolDeleteQuery request, CancellationToken cancellationToken)
    {
        if (request.Confirm != pool.Name)
        {
            return new PoolError(400, "confirmation_required", "Send confirm with the name of the pool. All its users are deleted for good.");
        }

        var entry = await audit.EntryAsync(HttpContext, pool.ProjectId, AuditActions.UserPoolDeleted, AuditTargets.UserPool, pool.Name);
        return await systemStore.DeleteDatabaseCheckedAsync(pool.ProjectId, pool.Database.Name, cancellationToken, entry) switch
        {
            bool => new PoolUserDeleted(pool.Name, true),
            SystemNotFound => new PoolError(404, "user_pool_not_found", "This project has no user pool with this name."),
            SystemConflict conflict => new PoolError(409, "conflict", conflict.Message),
            SystemBusy => new PoolError(409, "user_pool_busy", "The user pool is busy. Try again.", TimeSpan.FromSeconds(1)),
            SystemStorageError => new PoolError(503, "user_pool_unavailable", "The user pool could not be deleted. Try again.", TimeSpan.FromSeconds(1)),
        };
    }
}

public sealed class RotateUserPoolKeysEndpoint(UserPools pools, AuditStore audit) : PoolEndpoint<PoolNoInput, PoolJwks>
{
    public override void Configure()
    {
        Post(Root + "/keys/rotate");
        About("Rotate the signing key", "Publishes a new key at once and signs new access tokens with it 15 seconds later, so that every verifier knows it by then. The earlier key stays published for two hours, so tokens that are still valid keep working. Needs the scope auth:pools:manage.");
    }

    protected override async ValueTask<PoolResult<PoolJwks>> RunAsync(PoolContext pool, PoolNoInput request, CancellationToken cancellationToken)
    {
        var rotated = await pools.RotateKeysAsync(pool, cancellationToken);
        return rotated is PoolJwks
            ? await audit.RecordedAsync(HttpContext, rotated, pool.ProjectId, AuditActions.UserPoolKeysRotated, AuditTargets.UserPool, pool.Name)
            : rotated;
    }
}

public sealed class LinkPoolUserTenantEndpoint(UserPools pools, PoolTenantReach reach) : PoolEndpoint<PoolTenantLinkRequest, PoolTenantLink>
{
    public override void Configure()
    {
        Put(UserRoute + "/tenants/{tenantId}");
        About("Link a user to a tenant", "Links the user to a tenant of the project, with an optional role that your server interprets. A link gives no access to the tenant's databases by itself." + WriteUsers);
    }

    protected override async ValueTask<PoolResult<PoolTenantLink>> RunAsync(PoolContext pool, PoolTenantLinkRequest request, CancellationToken cancellationToken) =>
        await reach.RefusalAsync(HttpContext, pool.ProjectId, Value("tenantId"), mustExist: true, cancellationToken) is { } refusal
            ? refusal
            : await pools.LinkTenantAsync(pool, Value("userId"), Value("tenantId"), request.Role, cancellationToken);
}
