using TerraScale.Endpoints;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class ListDatabasesEndpoint(
    RequestAuth auth,
    SystemStore systemStore,
    ServerConfig config,
    PeerDiscovery discovery) : Endpoint<PageQuery, IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/databases");
        Alias("/databases");
        AuthenticateInHandler();
        Tags("Databases");
        Summary("List databases");
        Description("Lists ordinary databases with limit and cursor paging. Use the database directory with a tenant ID for tenant databases. API keys need read scope and may omit /projects/{projectId} to infer the project from the key.");
        Produces<DatabaseListResponse>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(PageQuery request, CancellationToken cancellationToken)
    {
        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess granted => await ListAsync(granted.Project, request, cancellationToken),
        };
    }

    private async ValueTask<IResult> ListAsync(ProjectInfo project, PageQuery query, CancellationToken cancellationToken)
    {
        var parsed = CursorPagination.Parse(query);
        return parsed switch
        {
            PageRequestInvalid invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message),
            PageRequest page => await ReadPageAsync(project, page, cancellationToken),
        };
    }

    private async ValueTask<IResult> ReadPageAsync(ProjectInfo project, PageRequest page, CancellationToken cancellationToken)
    {
        var includeSystem = !PlatformIdentity.IsPlatformProject(project.Id) || await IsSignedInOwnerAsync(project, cancellationToken);
        var res = await systemStore.ListDatabasesAsync(project.Id, page, cancellationToken);
        var knownRegions = DatabaseRegions.KnownRegions(config, discovery);
        return res switch
        {
            ItemPage<DatabaseInfo> items => Results.Json(
                new DatabaseListResponse(
                    [.. (includeSystem ? items.Items : items.Items.Where(static d => !d.IsPlatform))
                        .Select(d => d.Regions.Count > 0 ? d : d with { Regions = knownRegions })],
                    items.NextCursor),
                ServerJson.Options),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }

    private async ValueTask<bool> IsSignedInOwnerAsync(ProjectInfo project, CancellationToken cancellationToken)
    {
        var caller = await auth.ResolveCallerAsync(HttpContext, cancellationToken);
        return caller is AuthenticatedUser user && string.Equals(user.UserId, project.OwnerId, StringComparison.Ordinal);
    }
}
