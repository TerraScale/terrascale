using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Audit;

public sealed class ListAuditLogsEndpoint(RequestAuth auth, AuditStore store) : Endpoint<AuditLogQuery, IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/audit");
        AuthenticateInHandler();
        Tags(AuditLogQueries.Tag);
        Summary("List project audit log");
        Description("Lists the project's audit log newest first with optional action filter and limit/cursor paging. Any project member (viewer or higher) or an API key with the read scope may call it; IP addresses are only returned to owners, admins and admin-scoped keys.");
        Produces<AuditLogListResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override ValueTask<IResult> HandleAsync(AuditLogQuery request, CancellationToken cancellationToken) =>
        AuditLogQueries.HandleAsync(auth, store, HttpContext, HttpContext.Request.RouteValues["projectId"]?.ToString() ?? string.Empty, request, cancellationToken);
}
