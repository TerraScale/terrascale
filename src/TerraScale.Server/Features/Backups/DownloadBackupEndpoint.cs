using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Backups;

public readonly union DownloadBackupResult(
    BackupDownload,
    ApiConflict,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiServiceUnavailable,
    ApiInternalError);

public sealed class DownloadBackupEndpoint(DatabaseAccess access, AuditStore audit, BackupService? backups = null)
    : EndpointWithoutRequest<DownloadBackupResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/databases/{database}/backups/{backupId}/download");
        Alias("/databases/{database}/backups/{backupId}/download");
        AuthenticateInHandler();
        Tags("Backups");
        Summary("Download backup");
        Description("Streams a completed backup snapshot file. Requires the admin scope for API keys.");
    }

    public override async ValueTask<DownloadBackupResult> HandleAsync(CancellationToken cancellationToken)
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
            AuthorizedDatabase database => await DownloadAsync(backups, database, cancellationToken),
        };
    }

    private async ValueTask<DownloadBackupResult> DownloadAsync(
        BackupService backups,
        AuthorizedDatabase database,
        CancellationToken cancellationToken)
    {
        var backupId = DatabaseAccess.RouteValue(HttpContext, "backupId");
        var opened = await backups.OpenBackupDownloadAsync(database.Project.Id, database.Database.Name, backupId, cancellationToken);
        return opened switch
        {
            BackupDownload download => await audit.RecordedAsync<DownloadBackupResult>(
                HttpContext,
                download,
                database.Project.Id,
                AuditActions.BackupDownloaded,
                AuditTargets.Backup,
                backupId),
            BackupNotFound missing => new ApiNotFound(missing.Message, "backup_not_found"),
            BackupConflict conflict => new ApiConflict(conflict.Message, "backup_conflict"),
            BackupCorrupt corrupt => new ApiInternalError(corrupt.Message, "backup_corrupt"),
            BackupStorageFailure failure => new ApiInternalError(failure.Message, "storage_error"),
        };
    }
}
