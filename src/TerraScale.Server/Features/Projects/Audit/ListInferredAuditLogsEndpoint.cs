using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Audit;

public sealed class ListInferredAuditLogsEndpoint(RequestAuth auth, AuditStore store) : Endpoint<AuditLogQuery, IResult>
{
    public override void Configure()
    {
        Get("/audit");
        AuthenticateInHandler();
        Tags(AuditLogQueries.Tag);
        Summary("List audit log for the API key's project");
        Description("Lists the audit log of the project the API key belongs to, newest first, with optional action filter and limit/cursor paging. Requires an API key with the admin scope; user sessions must use /projects/{projectId}/audit.");
        Produces<AuditLogListResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
    }

    public override ValueTask<IResult> HandleAsync(AuditLogQuery request, CancellationToken cancellationToken) =>
        AuditLogQueries.HandleAsync(auth, store, HttpContext, string.Empty, request, cancellationToken);
}
