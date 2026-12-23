using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Tiering;

public readonly union DatabaseStorageResult(
    DatabaseStorageStatus,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiConflict,
    ApiServiceUnavailable,
    ApiInternalError);

public sealed class GetDatabaseStorageEndpoint(DatabaseAccess access, TieredStorageService? tiering = null)
    : EndpointWithoutRequest<DatabaseStorageResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/databases/{database}/storage");
        Alias("/databases/{database}/storage");
        AuthenticateInHandler();
        Tags("Storage");
        Summary("Get database storage");
        Description("Reports a database's storage tier and tiering state. Requires the read scope for API keys.");
    }

    public override async ValueTask<DatabaseStorageResult> HandleAsync(CancellationToken cancellationToken)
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
            AuthorizedDatabase database => await StatusAsync(tiering, database, cancellationToken),
        };
    }

    private static async ValueTask<DatabaseStorageResult> StatusAsync(
        TieredStorageService tiering,
        AuthorizedDatabase database,
        CancellationToken cancellationToken)
    {
        var status = await tiering.GetStatusAsync(database.Project.Id, database.Database.Name, cancellationToken);
        return status switch
        {
            DatabaseStorageStatus found => found,
            TierStorageFailure failure => new ApiInternalError(failure.Message, "storage_error"),
        };
    }
}
