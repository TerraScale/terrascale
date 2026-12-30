using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using TerraScale.Dashboard.Pages.Admin.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Admin.ViewModels;

internal readonly record struct AdminSuspensionsLoaded(IReadOnlyList<AdminAppSuspension> Items);

internal readonly record struct AdminSuspensionsLoadFailed(DashboardError Error);

internal readonly union AdminSuspensionsLoadOutcome(AdminSuspensionsLoaded, AdminSuspensionsLoadFailed);

internal static class AdminSuspensionsViewModel
{
    private const int MaxReasonLength = 500;
    private const int MaxIdLength = 128;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static readonly HttpClient SharedClient = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    })
    {
        Timeout = UiRegistration.ApiTimeout,
    };

    private sealed record ProjectSuspensions(AdminAppSuspension? ProjectSuspension, IReadOnlyList<AdminAppSuspension> Apps);

    internal static async Task<IReadOnlyList<AdminAppSuspension>> ForProjectAsync(
        DashboardTabScope scope, CancellationToken cancellationToken)
    {
        try
        {
            var path = $"/projects/{Uri.EscapeDataString(scope.RequireProjectId)}/apps/suspensions";
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(scope.Client.BaseUrl, path));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", scope.User.Token);
            using var response = await SharedClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return [];
            }

            var payload = await response.Content.ReadFromJsonAsync<ProjectSuspensions>(JsonOptions, cancellationToken).ConfigureAwait(false);
            return payload?.ProjectSuspension is { } project ? [project, .. payload.Apps] : payload?.Apps ?? [];
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return [];
        }
    }

    internal static async ValueTask<AdminSuspensionsLoadOutcome> ListAsync(
        DashboardTabScope scope,
        DashboardOptions options,
        IHttpClientFactory? httpFactory,
        CancellationToken cancellationToken)
    {
        try
        {
            var client = httpFactory?.CreateClient(DashboardSdkFactory.HttpClientName) ?? SharedClient;
            using var request = CreateRequest(HttpMethod.Get, "/admin/apps/suspensions", scope.User.Token, options);
            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return new AdminSuspensionsLoadFailed(await ReadErrorAsync(response, "Could not load app suspensions.", cancellationToken).ConfigureAwait(false));
            }

            var payload = await response.Content.ReadFromJsonAsync<AdminAppSuspensionList>(JsonOptions, cancellationToken).ConfigureAwait(false);
            return new AdminSuspensionsLoaded(payload?.Items ?? []);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new AdminSuspensionsLoadFailed(new DashboardError("App suspensions unavailable", "Could not reach the server to load active suspensions.", StatusCodes.Status503ServiceUnavailable, DashboardTones.Warn, "suspensions_unavailable"));
        }
    }

    internal static async ValueTask<ConsoleCommandOutcome> SuspendAsync(
        DashboardTabScope scope,
        DashboardOptions options,
        DashboardForm form,
        IHttpClientFactory? httpFactory,
        CancellationToken cancellationToken)
    {
        var projectId = form["projectId"].Trim();
        var appName = form["appName"].Trim().ToLowerInvariant();
        var reason = form["reason"].Trim();
        if (projectId.Length is 0 or > MaxIdLength)
        {
            return new ConsoleInvalid("Project required", "Select or enter the project ID to suspend.");
        }

        if (appName.Length > 32)
        {
            return new ConsoleInvalid("Invalid app name", "Enter a valid app name or leave it blank to suspend all apps in the project.");
        }

        if (reason.Length is 0 or > MaxReasonLength)
        {
            return new ConsoleInvalid("Reason required", $"Enter a suspension reason between 1 and {MaxReasonLength} characters.");
        }

        var path = appName.Length == 0
            ? $"/admin/projects/{Uri.EscapeDataString(projectId)}/apps/suspension"
            : $"/admin/projects/{Uri.EscapeDataString(projectId)}/apps/{Uri.EscapeDataString(appName)}/suspension";

        try
        {
            var client = httpFactory?.CreateClient(DashboardSdkFactory.HttpClientName) ?? SharedClient;
            using var request = CreateRequest(HttpMethod.Put, path, scope.User.Token, options);
            request.Content = JsonContent.Create(new AdminSuspendRequest(reason), options: JsonOptions);
            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var error = await ReadErrorAsync(response, "Could not suspend app.", cancellationToken).ConfigureAwait(false);
                return new ConsoleInvalid(error.Title, error.Message);
            }

            var target = appName.Length == 0 ? $"all apps in {projectId}" : $"{projectId}/{appName}";
            return new ConsoleApplied(null, DashboardTones.Warn, $"Suspended {target}. Data is preserved.", "App suspended");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new ConsoleInvalid("Request failed", "Could not reach the server to apply the suspension.");
        }
    }

    internal static async ValueTask<ConsoleCommandOutcome> ResumeAsync(
        DashboardTabScope scope,
        DashboardOptions options,
        DashboardForm form,
        IHttpClientFactory? httpFactory,
        CancellationToken cancellationToken)
    {
        var projectId = form["projectId"].Trim();
        var appName = form["appName"].Trim().ToLowerInvariant();
        if (projectId.Length is 0 or > MaxIdLength)
        {
            return new ConsoleInvalid("Project required", "Reload the admin page and try again.");
        }

        var path = appName.Length == 0
            ? $"/admin/projects/{Uri.EscapeDataString(projectId)}/apps/suspension"
            : $"/admin/projects/{Uri.EscapeDataString(projectId)}/apps/{Uri.EscapeDataString(appName)}/suspension";

        try
        {
            var client = httpFactory?.CreateClient(DashboardSdkFactory.HttpClientName) ?? SharedClient;
            using var request = CreateRequest(HttpMethod.Delete, path, scope.User.Token, options);
            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var error = await ReadErrorAsync(response, "Could not resume app.", cancellationToken).ConfigureAwait(false);
                return new ConsoleInvalid(error.Title, error.Message);
            }

            var target = appName.Length == 0 ? $"all apps in {projectId}" : $"{projectId}/{appName}";
            return new ConsoleApplied(null, DashboardTones.Ok, $"Resumed {target}.", "App resumed");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new ConsoleInvalid("Request failed", "Could not reach the server to resume serving.");
        }
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, string path, string token, DashboardOptions options)
    {
        var uri = new Uri(options.ApiBaseUri, path);
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (options.ConsoleSecret.Length > 0)
        {
            request.Headers.TryAddWithoutValidation(DashboardOptions.ConsoleHeader, options.ConsoleSecret);
        }

        return request;
    }

    private static async ValueTask<DashboardError> ReadErrorAsync(
        HttpResponseMessage response,
        string fallback,
        CancellationToken cancellationToken)
    {
        try
        {
            var api = await response.Content.ReadFromJsonAsync<AdminSuspensionApiError>(JsonOptions, cancellationToken).ConfigureAwait(false);
            var message = string.IsNullOrWhiteSpace(api?.Message) ? fallback : api.Message;
            return new DashboardError("Suspension request failed", message, (int)response.StatusCode, DashboardTones.Danger, api?.Code ?? "request_failed");
        }
        catch (JsonException)
        {
            return new DashboardError("Suspension request failed", fallback, (int)response.StatusCode, DashboardTones.Danger, "request_failed");
        }
    }
}
