using TerraScale.Endpoints;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Backups;

public readonly union RestoreBackupResult(
    RestoreBackupResponse,
    ApiConflict,
    ApiPayloadTooLarge,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiServiceUnavailable,
    ApiInternalError);

public sealed class RestoreBackupEndpoint(DatabaseAccess access, AuditStore audit, BackupService? backups = null)
    : EndpointWithoutRequest<RestoreBackupResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/databases/{database}/backups/{backupId}/restore");
        Alias("/databases/{database}/backups/{backupId}/restore");
        AuthenticateInHandler();
        Tags("Backups");
        Summary("Restore backup");
        Description("Replaces the database contents with a completed backup. Requires the admin scope for API keys.");
    }

    public override async ValueTask<RestoreBackupResult> HandleAsync(CancellationToken cancellationToken)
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
            AuthorizedDatabase database => await RestoreAsync(backups, database, cancellationToken),
        };
    }

    private async ValueTask<RestoreBackupResult> RestoreAsync(
        BackupService backups,
        AuthorizedDatabase database,
        CancellationToken cancellationToken)
    {
        var backupId = DatabaseAccess.RouteValue(HttpContext, "backupId");
        var restored = await backups.RestoreBackupAsync(database.Project.Id, database.Database.Name, backupId, cancellationToken);
        return restored switch
        {
            RestoreBackupResponse response => await audit.RecordedAsync(
                HttpContext,
                response,
                database.Project.Id,
                AuditActions.BackupRestored,
                AuditTargets.Backup,
                backupId,
                AuditStore.Details(("database", database.Database.Name))),
            BackupNotFound missing => new ApiNotFound(missing.Message, "backup_not_found"),
            BackupConflict conflict => new ApiConflict(conflict.Message, "backup_conflict"),
            BackupCorrupt corrupt => new ApiInternalError(corrupt.Message, "backup_corrupt"),
            BackupTooLarge tooLarge => new ApiPayloadTooLarge(tooLarge.Message, "backup_too_large"),
            BackupStorageFailure failure => new ApiInternalError(failure.Message, "storage_error"),
        };
    }
}
