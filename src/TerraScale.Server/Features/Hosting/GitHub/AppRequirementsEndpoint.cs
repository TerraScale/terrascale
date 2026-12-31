using System.Text.Json;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Schema;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Hosting.Management;
using TerraScale.Server.Features.Hosting.Secrets;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.GitHub;

public sealed record AppRequirementsRequest(JsonElement Manifest, string[]? Collections = null, string[]? Secrets = null);

public sealed class AppRequirementsEndpoint(RequestAuth auth, SystemStore system, ServerConfig config, DocumentEngine engine,
    ResolveAppLimits? limits = null, AppSecretStore? secrets = null) : Endpoint<AppRequirementsRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/apps/{app}/requirements");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Check missing app resources");
        Description("Returns only missing database names, main database collection names and secret names for a proposed deployment.");
    }

    public override async ValueTask<IResult> HandleAsync(AppRequirementsRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var app = DatabaseAccess.RouteValue(HttpContext, "app");
        return await Abuse.AppDeploymentAccess.AuthorizeAsync(auth, HttpContext, app, cancellationToken) switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess granted => await CheckAsync(new AppKey(granted.Project.Id, app), request, cancellationToken),
        };
    }

    private async ValueTask<IResult> CheckAsync(AppKey key, AppRequirementsRequest request, CancellationToken ct)
    {
        if (limits is null || secrets is null) { return AppEndpointSupport.Disabled(); }
        var collections = request.Collections ?? [];
        var names = request.Secrets ?? [];
        if (request.Manifest.ValueKind != JsonValueKind.Object || collections.Length > 200 || names.Length > AppSecretLimits.MaxPerApp
            || collections.Any(static name => !Identifiers.IsValidName(name)) || names.Any(static name => !AppSecretNames.IsValid(name)))
        {
            return AppManagementSupport.BadRequest("Check the manifest, collection names and secret names.");
        }
        var parsed = AppManifestReader.Read(request.Manifest, await limits(key.ProjectId, ct));
        if (parsed is HostingError error) { return AppEndpointSupport.Error(error); }
        if (parsed is not AppManifest manifest || manifest.Name != key.Name)
        {
            return AppManagementSupport.BadRequest("Use the same app name in the manifest and URL.");
        }
        var missing = new HashSet<string>(StringComparer.Ordinal);
        var absent = new List<string>();
        foreach (var (binding, database) in manifest.Databases)
        {
            if (database.Tenant || database.Name is not { } name) { continue; }
            var resolved = await AppManagementSupport.ResolveBoundDatabaseAsync(system, config, key, manifest, binding, ct);
            switch (resolved)
            {
                case BindingUnavailable:
                    missing.Add(name);
                    if (binding == "main") { absent.AddRange(collections); }
                    break;
                case DatabaseCopying:
                    return RequestAuth.ErrorResult(409, "database_copying", "Wait for the database copy to finish.");
                case DatabaseInfo db:
                    if (binding != "main") { continue; }
                    foreach (var collection in collections.Distinct(StringComparer.Ordinal))
                    {
                        switch (await engine.GetCollectionAsync(SystemStore.ResolveEngineKey(key.ProjectId, db.Name), collection, ct))
                        {
                            case CollectionDefinition: break;
                            case CollectionNotFound: absent.Add(collection); break;
                            case StorageFailure: return AppEndpointSupport.Error(HostingError.Storage());
                        }
                    }
                    break;
            }
        }
        var existing = new HashSet<string>(StringComparer.Ordinal);
        if (names.Length != 0)
        {
            switch (await secrets.ListAsync(key, ct))
            {
                case AppSecretListResponse list: existing.UnionWith(list.Items.Select(static item => item.Name)); break;
                case HostingError failure: return AppEndpointSupport.Error(failure);
            }
        }
        return Results.Json(new { databases = missing, collections = absent, secrets = names.Except(existing, StringComparer.Ordinal) }, ServerJson.Options);
    }
}
