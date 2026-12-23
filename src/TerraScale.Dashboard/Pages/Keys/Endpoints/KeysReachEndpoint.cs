using TerraScale.Dashboard.Pages.Keys.Models;
using TerraScale.Dashboard.Pages.Keys.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Keys.Endpoints;

public sealed class KeysReachEndpoint(DashboardTabScopes scopes) : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Get(KeysRoutes.ReachRoute);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        var keyId = DashboardUrls.Query(HttpContext, KeysRoutes.ReachKeyQuery);
        return scopes.RespondAsync(HttpContext, KeysRoutes.Key, scope => LoadAsync(scope, keyId, cancellationToken), cancellationToken);
    }

    private static async ValueTask<DatastarResponse> LoadAsync(DashboardTabScope scope, string keyId, CancellationToken cancellationToken)
    {
        if (scope.ProjectId is not { Length: > 0 } projectId || keyId.Length is 0 or > 64 || !keyId.All(static c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
        {
            return WorkspaceResponses.Invalid("Choose an API key first.");
        }

        var elementId = KeysRoutes.ReachElementId(keyId);
        return await scope.Client.Projects.ListKeyTenantsAsync(projectId, keyId, cancellationToken) switch
        {
            KeyTenantReachResponse reach => DatastarResults.Patch<KeyReachList>(
                DashboardResponses.Parameters((nameof(KeyReachList.ElementId), elementId), (nameof(KeyReachList.Reach), reach)),
                $"#{elementId}",
                DatastarPatchMode.Replace),
            ApiFailure => DatastarResults.Patch<KeyReachList>(
                DashboardResponses.Parameters((nameof(KeyReachList.ElementId), elementId), (nameof(KeyReachList.Problem), KeysRoutes.ReachUnavailableMessage)),
                $"#{elementId}",
                DatastarPatchMode.Replace),
        };
    }
}
