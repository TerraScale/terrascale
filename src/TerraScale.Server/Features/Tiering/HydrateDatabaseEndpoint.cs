using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Tiering;

public sealed record HydrateDatabaseResponse(
    string DatabaseKey,
    string DatabaseName,
    string Tier,
    bool Hydrated,
    long RawBytes);

public readonly union HydrateDatabaseResult(
    HydrateDatabaseResponse,
    ApiBadRequest,
    ApiConflict,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiServiceUnavailable,
    ApiInternalError);

public sealed class HydrateDatabaseEndpoint(DatabaseAccess access, AuditStore audit, TieredStorageService? tiering = null)
    : EndpointWithoutRequest<HydrateDatabaseResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/databases/{database}/hydrate");
        Alias("/databases/{database}/hydrate");
        AuthenticateInHandler();
        Tags("Storage");
        Summary("Hydrate database");
        Description("Restores a cold database to local hot storage ahead of traffic. Requires the admin scope for API keys.");
    }

    public override async ValueTask<HydrateDatabaseResult> HandleAsync(CancellationToken cancellationToken)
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
            AuthorizedDatabase database => await HydrateAsync(tiering, database, cancellationToken),
        };
    }

    private async ValueTask<HydrateDatabaseResult> HydrateAsync(
        TieredStorageService tiering,
        AuthorizedDatabase database,
        CancellationToken cancellationToken)
    {
        var databaseKey = SystemStore.ResolveEngineKey(database.Project.Id, database.Database.Name);
        if (PlatformIdentity.IsProtectedDatabase(database.Project.Id, database.Database.Name))
        {
            return new HydrateDatabaseResponse(databaseKey, database.Database.Name, StorageTier.Hot, false, tiering.LocalBytes(databaseKey));
        }

        var hydrated = await tiering.HydrateDatabaseAsync(databaseKey, cancellationToken);
        return hydrated switch
        {
            TierHydrated done => await audit.RecordedAsync<HydrateDatabaseResult>(
                HttpContext,
                new HydrateDatabaseResponse(databaseKey, database.Database.Name, StorageTier.Hot, true, done.RawBytes),
                database.Project.Id,
                AuditActions.DatabaseHydrated,
                AuditTargets.Database,
                database.Database.Name),
            TierAlreadyHot hot => new HydrateDatabaseResponse(databaseKey, database.Database.Name, StorageTier.Hot, false, tiering.LocalBytes(hot.DatabaseKey)),
            TierNotInColdStore => new ApiConflict("Database has no cold snapshot and no local data on this node.", "database_empty"),
            TierSnapshotCorrupt => new ApiInternalError("The cold snapshot failed verification.", "snapshot_corrupt"),
            TierSnapshotStale => new ApiConflict("The cold snapshot predates the latest restore.", "snapshot_stale"),
            TierTombstoned => new ApiConflict("The database was deleted after its cold snapshot was taken.", "database_deleted"),
            TierDisabled disabled => new ApiBadRequest(disabled.Message, "tiering_disabled"),
            TierStorageFailure => new ApiServiceUnavailable("Cold storage is temporarily unavailable; retry shortly.", "cold_storage_unavailable"),
        };
    }
}
