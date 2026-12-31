using System.Net.Http.Headers;
using System.Text.Json;

namespace TerraScale.Cli.Auth;

internal static partial class CliConnections
{
    private static async ValueTask<CliConnectionResult> GitHubAsync(string requestUrl, CancellationToken ct)
    {
        var failure = new CliAuthFailure("GitHub sign-in failed. Check id-token: write and run ts ci github again.", "github_sign_in_failed");
        if (!Uri.TryCreate(requestUrl, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps
            || url.UserInfo.Length != 0 || url.Fragment.Length != 0
            || Environment.GetEnvironmentVariable("ACTIONS_ID_TOKEN_REQUEST_TOKEN") is not { Length: > 0 } secret
            || Program.HasControlChars(secret))
        {
            return failure;
        }

        try
        {
            var separator = url.Query.Length == 0 ? "?" : "&";
            using var request = new HttpRequestMessage(HttpMethod.Get, url.AbsoluteUri + separator + "audience=" + Uri.EscapeDataString(DefaultEndpoint));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
            using var github = await Client.SendAsync(request, ct);
            if (!github.IsSuccessStatusCode)
            {
                return failure;
            }
            var identity = await github.Content.ReadFromJsonAsync<JsonElement>(Program.CompactJson, ct);
            if (!identity.TryGetProperty("value", out var value) || value.GetString() is not { Length: > 0 } token)
            {
                return failure;
            }
            var app = Environment.GetEnvironmentVariable("TERRASCALE_ACTION_APP");
            using var body = JsonContent.Create(new { token, app }, options: Program.CompactJson);
            using var response = await Client.PostAsync(DefaultEndpoint + "/auth/github/token", body, ct);
            if (!response.IsSuccessStatusCode)
            {
                return failure;
            }
            var result = await response.Content.ReadFromJsonAsync<JsonElement>(Program.CompactJson, ct);
            if (result.TryGetProperty("projectId", out var project) && project.GetString() is { Length: > 0 } id
                && result.TryGetProperty("accessToken", out var access) && access.GetString() is { Length: > 0 } key)
            {
                return new CliConnection(new Uri(DefaultEndpoint), id, key) { IsGitHub = true };
            }
            return failure;
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or InvalidOperationException or FormatException
            || error is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return failure;
        }
    }
}
