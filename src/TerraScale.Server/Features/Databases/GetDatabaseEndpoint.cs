using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed record DatabaseDetailsResponse(
    string Id,
    string ProjectId,
    string Name,
    DateTimeOffset CreatedAt,
    int CollectionCount,
    string Tier,
    bool Hot,
    long LocalBytes,
    long LastSeq,
    long MaxHlc,
    long RestoreEpoch,
    IReadOnlyList<string> Regions)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DatabaseFork? Fork { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TenantDatabaseBinding? Tenant { get; init; }

    public string Consistency { get; init; } = Features.Consistency.DatabaseConsistency.Eventual;
}

public sealed class GetDatabaseEndpoint(
    DatabaseAccess dbAccess,
    DocumentEngine engine,
    ServerConfig config,
    PeerDiscovery discovery) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/databases/{database}");
        Alias("/databases/{database}");
        AuthenticateInHandler();
        Tags("Databases");
        Summary("Get database");
        Description("Returns a database's metadata. Requires the read scope for API keys. Tenant databases also return their tenant binding and require a project admin API key or a signed-in project Admin or Owner.");
        Produces<DatabaseDetailsResponse>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db => Map(db, await engine.GetDatabaseStorageInfoAsync(db.EngineKey, cancellationToken)),
        };
    }

    private IResult Map(AuthorizedDatabase db, DatabaseStorageInfoOutcome outcome) => outcome switch
    {
        DatabaseStorageInfo info => Results.Json(
            new DatabaseDetailsResponse(
                db.Database.Id,
                db.Database.ProjectId,
                db.Database.Name,
                db.Database.CreatedAt,
                info.CollectionCount,
                info.Tier,
                info.Hot,
                info.LocalBytes,
                info.LastSeq,
                info.MaxHlc,
                info.RestoreEpoch,
                DatabaseRegions.EffectiveRegions(db.Database.Regions, DatabaseRegions.KnownRegions(config, discovery)))
            {
                Fork = db.Database.Fork,
                Tenant = db.Database.Tenant,
                Consistency = db.Database.Consistency,
            },
            ServerJson.Options),
        StorageFailure s => RequestAuth.MapEngineError(s),
    };
}
