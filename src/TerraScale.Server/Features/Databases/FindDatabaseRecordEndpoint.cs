using Microsoft.AspNetCore.Routing;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class FindDatabaseRecordEndpoint(PeerAuth peerAuth, SystemStore systemStore) : EndpointWithoutRequest<IResult>
{
    internal const string Path = "internal/replication/database-record";

    public override void Configure()
    {
        Get("/" + Path);
        AuthenticateInHandler();
        Tags("Replication");
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<DatabaseRecordAnswer>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        peerAuth.Verify(HttpContext) switch
        {
            PeerUnauthorized denied => PeerAuth.UnauthorizedResult(denied),
            PeerRefused refused => PeerAuth.RefusedResult(refused),
            PeerAuthorized => await FindAsync(cancellationToken),
        };

    private async ValueTask<IResult> FindAsync(CancellationToken cancellationToken)
    {
        var projectId = HttpContext.Request.Query["project"].ToString();
        var database = HttpContext.Request.Query["database"].ToString();
        if (!Identifiers.IsValidDocumentId(projectId) || !Identifiers.IsValidName(database))
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_database", "The project or the database name is not valid.");
        }

        return await systemStore.GetDatabaseByNameAsync(projectId, database, cancellationToken) switch
        {
            DatabaseInfo => Results.Json(new DatabaseRecordAnswer(true), ServerJson.Options),
            SystemNotFound => Results.Json(new DatabaseRecordAnswer(false), ServerJson.Options),
            SystemStorageError => PeerAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "record_unknown", "This node cannot read its database records right now."),
        };
    }
}
