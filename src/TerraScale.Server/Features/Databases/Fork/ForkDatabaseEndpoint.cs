using TerraScale.Endpoints;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class ForkDatabaseEndpoint(DatabaseAccess access, RequestAuth auth, FeatureGateStore features)
    : Endpoint<ForkDatabaseRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/databases/{database}/fork");
        Alias("/databases/{database}/fork");
        AuthenticateInHandler();
        Tags("Databases");
        Summary("Fork database");
        Description("Start a project database copy. Poll the new database every two seconds until ready or failed.");
        Produces<DatabaseInfo>(202);
    }

    public override async ValueTask<IResult> HandleAsync(ForkDatabaseRequest request, CancellationToken cancellationToken)
    {
        if (await auth.ResolveCallerAsync(HttpContext, cancellationToken) is AuthenticatedApiKey { TenantAccess.IsAll: false } or AuthenticatedApiKey { IsTenantToken: true })
        {
            return RequestAuth.ErrorResult(403, "tenant_key", "Use a project admin key without tenant limits.");
        }

        return await access.AuthorizeAsync(HttpContext, cancellationToken) switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db when db.Database.Tenant is not null || db.Database.IsUserPool || db.Database.IsPlatform =>
                RequestAuth.ErrorResult(400, "unsupported_source", "Choose a project database. Tenant and internal databases cannot be copied."),
            AuthorizedDatabase db => await PlatformFeatures.RunAsync(features, PlatformFeatures.Databases, db.Project.OwnerId,
                () => StartAsync(db, request, cancellationToken), cancellationToken),
        };
    }

    private async ValueTask<IResult> StartAsync(AuthorizedDatabase source, ForkDatabaseRequest request, CancellationToken ct)
    {
        var service = HttpContext.RequestServices.GetRequiredService<ForkService>();
        return await service.StartAsync(HttpContext, source, request, null, ct) switch
        {
            DatabaseInfo db => Results.Json(db, ServerJson.Options, statusCode: 202),
            ForkRefused { RunningFork: { } name } error =>
                Results.Json(new { error.Code, error.Message, name }, ServerJson.Options, statusCode: error.Status),
            ForkRefused error => RequestAuth.ErrorResult(error.Status, error.Code, error.Message),
        };
    }
}
