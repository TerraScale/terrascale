using TerraScale.Endpoints;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;
using TerraScale.Storage;

namespace TerraScale.Server.Features.Backups;

public readonly union CreateBackupResult(
    ApiCreated<BackupInfo>,
    ApiBadRequest,
    ApiConflict,
    ApiPayloadTooLarge,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiServiceUnavailable,
    ApiInternalError);

public sealed class CreateBackupEndpoint(DatabaseAccess access, AuditStore audit, TimeProvider timeProvider, IHostApplicationLifetime lifetime, BackupService? backups = null)
    : Endpoint<CreateBackupRequest, CreateBackupResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/databases/{database}/backups");
        Alias("/databases/{database}/backups");
        AuthenticateInHandler();
        Tags("Backups");
        Summary("Create backup");
        Description("Backs up a database and returns the backup record when it is complete. A backup that has started runs to its end even when the connection is cut; list the backups to find it. Requires the admin scope for API keys.");
    }

    public override async ValueTask<CreateBackupResult> HandleAsync(CreateBackupRequest request, CancellationToken cancellationToken)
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
            AuthorizedDatabase database => await CreateAsync(backups, database, request.Label, lifetime.ApplicationStopping),
        };
    }

    private async ValueTask<CreateBackupResult> CreateAsync(
        BackupService backups,
        AuthorizedDatabase database,
        string? label,
        CancellationToken cancellationToken)
    {
        var created = await backups.CreateBackupAsync(database.Project.Id, database.Database.Name, label, cancellationToken);
        return created switch
        {
            BackupInfo info => await audit.RecordedAsync(
                HttpContext,
                new ApiCreated<BackupInfo>($"/projects/{info.ProjectId}/databases/{info.DatabaseName}/backups/{info.Id}", info),
                info.ProjectId,
                AuditActions.BackupCreated,
                AuditTargets.Backup,
                info.Id,
                AuditStore.Details(("database", info.DatabaseName))),
            BackupInvalid invalid => new ApiBadRequest(invalid.Message, "validation_error"),
            BackupConflict conflict => new ApiConflict(conflict.Message, "backup_conflict"),
            BackupTooLarge tooLarge => new ApiPayloadTooLarge(tooLarge.Message, "backup_too_large"),
            BackupUploadRefused refused => new ApiServiceUnavailable(
                ObjectUploads.RefusedMessage, StorageError.UploadBudgetExhaustedCode, ObjectUploads.RetryAfter(refused.RetryAt, timeProvider)),
            BackupStorageFailure failure => new ApiInternalError(failure.Message, "storage_error"),
        };
    }
}
