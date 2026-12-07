using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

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

public sealed class EvictDatabaseEndpoint(DatabaseAccess access, TieredStorageService? tiering = null)
    : EndpointWithoutRequest<EvictDatabaseResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/databases/{database}/evict");
        Alias("/databases/{database}/evict");
        AuthenticateInHandler();
        Tags("Storage");
        Summary("Evict database");
        Description("Moves an idle database to cold object storage; it is hydrated again on next access. Requires the admin scope for API keys.");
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
                ApiInternalError error => error,
            },
            AuthorizedDatabase database => await EvictAsync(tiering, database, cancellationToken),
        };
    }

    private static async ValueTask<EvictDatabaseResult> EvictAsync(
        TieredStorageService tiering,
        AuthorizedDatabase database,
        CancellationToken cancellationToken)
    {
        if (PlatformIdentity.IsSystemDatabase(database.Project.Id, database.Database.Name))
        {
            return new ApiConflict(TieredStorageService.SystemDatabaseProtectedMessage, "system_database_protected");
        }

        var evicted = await tiering.EvictDatabaseNowAsync(database.Project.Id, database.Database.Name, cancellationToken);
        return evicted switch
        {
            EvictDatabaseResponse response => response,
            TierNotFound missing => new ApiConflict(missing.Message, "database_empty"),
            TierEvictConflict conflict => new ApiConflict(conflict.Message, "eviction_conflict"),
            TierInvalidDatabase invalid => new ApiBadRequest(invalid.Message, "invalid_database"),
            TierDisabled disabled => new ApiBadRequest(disabled.Message, "tiering_disabled"),
            TierStorageFailure failure => new ApiInternalError(failure.Message, "storage_error"),
        };
    }
}
