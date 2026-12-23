using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;
using TerraScale.Storage;

namespace TerraScale.Server.Features.Tiering;

public readonly union EvictDatabaseResult(
    EvictDatabaseResponse,
    ApiBadRequest,
    ApiConflict,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiServiceUnavailable,
    ApiInternalError);

public sealed class EvictDatabaseEndpoint(DatabaseAccess access, AuditStore audit, TimeProvider timeProvider, TieredStorageService? tiering = null)
    : EndpointWithoutRequest<EvictDatabaseResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/databases/{database}/evict");
        Alias("/databases/{database}/evict");
        AuthenticateInHandler();
        Tags("Storage");
        Summary("Evict database");
        Description("Moves a database to a compressed snapshot in cold object storage. Reads by ID and small queries can fetch individual blocks. New snapshots use variable block sizes to reduce transfer on uncached reads. When a node retains the lookup index and a document fits in one block, a read by ID can use one request to cold storage even after a restart. Writes and broader queries load the database automatically. Requires the admin scope for API keys.");
    }

    public override async ValueTask<EvictDatabaseResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (tiering is null)
        {
            return DatabaseAccessResults.FeatureUnavailable("Tiered storage");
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
            AuthorizedDatabase database => await EvictAsync(tiering, database, cancellationToken),
        };
    }

    private async ValueTask<EvictDatabaseResult> EvictAsync(
        TieredStorageService tiering,
        AuthorizedDatabase database,
        CancellationToken cancellationToken)
    {
        if (PlatformIdentity.IsProtectedDatabase(database.Project.Id, database.Database.Name))
        {
            return new ApiConflict(TieredStorageService.SystemDatabaseProtectedMessage, "system_database_protected");
        }

        var evicted = await tiering.EvictDatabaseNowAsync(database.Project.Id, database.Database.Name, cancellationToken);
        return evicted switch
        {
            EvictDatabaseResponse response => await audit.RecordedAsync<EvictDatabaseResult>(
                HttpContext,
                response,
                database.Project.Id,
                AuditActions.DatabaseEvicted,
                AuditTargets.Database,
                database.Database.Name),
            TierNotFound missing => new ApiConflict(missing.Message, "database_empty"),
            TierEvictConflict conflict => new ApiConflict(conflict.Message, "eviction_conflict"),
            TierInvalidDatabase invalid => new ApiBadRequest(invalid.Message, "invalid_database"),
            TierDisabled disabled => new ApiBadRequest(disabled.Message, "tiering_disabled"),
            TierUploadRefused refused => new ApiServiceUnavailable(
                ObjectUploads.RefusedMessage, StorageError.UploadBudgetExhaustedCode, ObjectUploads.RetryAfter(refused.RetryAt, timeProvider)),
            TierStorageFailure failure => new ApiInternalError(failure.Message, "storage_error"),
        };
    }
}
