using TerraScale.Endpoints;
using TerraScale.Server.Features.Consistency;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class UpdateDatabaseEndpoint(
    DatabaseAccess dbAccess,
    AuditStore audit,
    StrongAuthority strong) : Endpoint<UpdateDatabaseRequest, IResult>
{
    public override void Configure()
    {
        Patch("/projects/{projectId}/databases/{database}");
        Alias("/databases/{database}");
        AuthenticateInHandler();
        Tags("Databases");
        Summary("Update database");
        Description("Changes how the database settles conflicting writes: eventual, regional or strong. Writes wait for a moment while its servers catch up with each other, and no data is moved or lost. Every server of the database must be online. Requires the admin scope for API keys.");
        Produces<DatabaseInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override async ValueTask<IResult> HandleAsync(UpdateDatabaseRequest request, CancellationToken cancellationToken)
    {
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase granted => await UpdateAsync(granted.Database, request.Consistency),
        };
    }

    private async ValueTask<IResult> UpdateAsync(DatabaseInfo database, string? consistency)
    {
        if (consistency is null || !DatabaseConsistency.IsKnown(consistency))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "consistency must be 'eventual', 'regional' or 'strong'.");
        }

        if (database.IsPlatform || database.IsUserPool)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "system_database_protected", "The consistency of a system database cannot be changed.");
        }

        if (database.Tenant is not null && consistency is DatabaseConsistency.Strong)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "The consistency of a tenant database must be 'eventual' or 'regional'.");
        }

        if (string.Equals(consistency, database.Consistency, StringComparison.Ordinal))
        {
            return Results.Json(database, ServerJson.Options);
        }

        return await strong.ChangeConsistencyAsync(database, consistency) switch
        {
            StrongChanged changed => await audit.RecordedAsync(
                HttpContext,
                Results.Json(changed.Database, ServerJson.Options),
                database.ProjectId,
                AuditActions.DatabaseUpdated,
                AuditTargets.Database,
                database.Name,
                AuditStore.Details(("consistency", consistency))),
            StrongNotChanged refused => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, StrongAuthority.NotOfferedCode, refused.Reason),
        };
    }
}
