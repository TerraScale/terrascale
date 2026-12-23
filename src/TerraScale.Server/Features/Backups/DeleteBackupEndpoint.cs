using TerraScale.Endpoints;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Backups;

public readonly union DeleteBackupResult(
    BackupDeletedResponse,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiConflict,
    ApiServiceUnavailable,
    ApiInternalError);

public sealed class DeleteBackupEndpoint(DatabaseAccess access, AuditStore audit, BackupService? backups = null)
    : EndpointWithoutRequest<DeleteBackupResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/databases/{database}/backups/{backupId}");
        Alias("/databases/{database}/backups/{backupId}");
        AuthenticateInHandler();
        Tags("Backups");
        Summary("Delete backup");
        Description("Deletes a database backup and its stored snapshot. Requires the admin scope for API keys.");
    }

    public override async ValueTask<DeleteBackupResult> HandleAsync(CancellationToken cancellationToken)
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
            AuthorizedDatabase database => await DeleteAsync(backups, database, cancellationToken),
        };
    }

    private async ValueTask<DeleteBackupResult> DeleteAsync(
        BackupService backups,
        AuthorizedDatabase database,
        CancellationToken cancellationToken)
    {
        var backupId = DatabaseAccess.RouteValue(HttpContext, "backupId");
        var deleted = await backups.DeleteBackupAsync(database.Project.Id, database.Database.Name, backupId, cancellationToken);
        return deleted switch
        {
            BackupDeletedResponse response => await audit.RecordedAsync(
                HttpContext,
                response,
                database.Project.Id,
                AuditActions.BackupDeleted,
                AuditTargets.Backup,
                backupId,
                AuditStore.Details(("database", database.Database.Name))),
            BackupNotFound missing => new ApiNotFound(missing.Message, "backup_not_found"),
            BackupStorageFailure failure => new ApiInternalError(failure.Message, "storage_error"),
        };
    }
}
