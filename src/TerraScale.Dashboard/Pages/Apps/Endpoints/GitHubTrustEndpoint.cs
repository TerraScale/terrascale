using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using TerraScale.Dashboard.Pages.Apps.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Apps.Endpoints;

internal sealed record RepositoryTrust(string Id, string Repository, string App, string ProductionBranch, DateTimeOffset CreatedAt, DateTimeOffset? LastUsedAt, string PreviewData, string PreviewSecrets);
internal sealed record TrustList(RepositoryTrust[] Items);

public sealed class GitHubTrustEndpoint(
    DashboardTabScopes scopes, DashboardOptions options, TimeProvider timeProvider,
    IEnumerable<IAppSectionProvider> sectionProviders, IEnumerable<IAppListPanelProvider> panelProviders)
    : AppsCommandEndpoint(scopes, options, timeProvider, sectionProviders, panelProviders)
{
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    }) { Timeout = UiRegistration.ApiTimeout };

    protected override string ActionPath => "github-trust";

    private static HttpRequestMessage Request(DashboardTabScope scope, HttpMethod method, string suffix = "")
    {
        var path = $"/projects/{Uri.EscapeDataString(scope.RequireProjectId)}/github/trusts{suffix}";
        var request = new HttpRequestMessage(method, new Uri(scope.Client.BaseUrl, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", scope.User.Token);
        return request;
    }

    internal static async Task<RepositoryTrust[]?> LoadAsync(DashboardTabScope scope, string app, CancellationToken ct)
    {
        try
        {
            using var request = Request(scope, HttpMethod.Get);
            using var response = await Client.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) { return null; }
            var list = await response.Content.ReadFromJsonAsync<TrustList>(ct);
            return list?.Items.Where(t => t.App == app).ToArray();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException) { return null; }
    }

    protected override async ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken)
    {
        var id = form["trustId"];
        var remove = !string.IsNullOrEmpty(id);
        if (!AppsRoutes.IsValidName(form["app"]) || (remove && !Guid.TryParseExact(id, "N", out _)))
        {
            return new ConsoleInvalid("Check the app", "Refresh Settings and try again.");
        }
        try
        {
            using var request = remove ? Request(scope, HttpMethod.Delete, "/" + id) : Request(scope, HttpMethod.Post);
            if (!remove)
            {
                request.Content = JsonContent.Create(new
                {
                    app = form["app"], repository = form["repository"].Trim(), productionBranch = form["productionBranch"].Trim(), allowPreviews = true,
                    previewData = form["previewData"],
                    previewSecrets = form["previewSecrets"],
                });
            }
            using var response = await Client.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                return new ConsoleApplied(null, DashboardTones.Ok, remove ? "Repository removed." : "Repository added.", "GitHub");
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { }
        return new ConsoleInvalid("GitHub settings unchanged", "Check the repository, branch and your project permissions, then try again.");
    }
}
