using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Backups;

public readonly union ListBackupsResult(
    BackupListResponse,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiConflict,
    ApiServiceUnavailable,
    ApiInternalError);

public sealed class ListBackupsEndpoint(DatabaseAccess access, BackupService? backups = null)
    : EndpointWithoutRequest<ListBackupsResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/databases/{database}/backups");
        Alias("/databases/{database}/backups");
        AuthenticateInHandler();
        Tags("Backups");
        Summary("List backups");
        Description("Lists a database's backups and their status, plus the automatic backup schedule and retention policy. Requires the admin scope for API keys.");
    }

    public override async ValueTask<ListBackupsResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (backups is null)
        {
            return DatabaseAccessResults.FeatureUnavailable("Backups");
        }

        var authorized = await access.AuthorizeAsync(HttpContext, cancellationToken);
        return authorized switch
        {
            AccessDenied denied => DatabaseAccessResults.From(denied) switch
            {
                ApiUnauthorized unauthorized => unauthorized,
                ApiForbidden forbidden => forbidden,
                ApiNotFound notFound => notFound,
                ApiConflict conflict => conflict,
                ApiInternalError error => error,
            },
            AuthorizedDatabase database => await ListAsync(backups, database, cancellationToken),
        };
    }

    private static async ValueTask<ListBackupsResult> ListAsync(
        BackupService backups,
        AuthorizedDatabase database,
        CancellationToken cancellationToken)
    {
        var schedule = PlatformIdentity.IsProtectedDatabase(database.Project.Id, database.Database.Name)
            ? new BackupSchedule(false, 0, 0, 0)
            : BackupSchedule.From(backups.Config);
        var listed = await backups.ListBackupsAsync(database.Project.Id, database.Database.Name, cancellationToken);
        return listed switch
        {
            BackupListResponse response => response with { Schedule = schedule },
            BackupStorageFailure failure => new ApiInternalError(failure.Message, "storage_error"),
        };
    }
}
