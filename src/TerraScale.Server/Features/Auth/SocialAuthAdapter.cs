using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public readonly record struct SocialProviderReady(string Provider, SocialProviderConfig Settings);

public readonly record struct SocialProviderUnsupported(string Provider);

public readonly record struct SocialProviderNotConfigured(string Provider);

public readonly record struct SocialUpstreamFailure(string Provider, string Reason);

public readonly union SocialProviderOutcome(SocialProviderReady, SocialProviderUnsupported, SocialProviderNotConfigured);

public readonly union SocialAuthorizationUrlOutcome(string, SocialProviderUnsupported, SocialProviderNotConfigured);

public readonly union SocialProfileOutcome(SocialUserProfile, SocialProviderUnsupported, SocialProviderNotConfigured, SocialUpstreamFailure);

public sealed class SocialAuthAdapter(IHttpClientFactory httpClientFactory, ServerConfig config)
{
    public const string Google = "google";
    public const string GitHub = "github";

    private const string GoogleAuthorizeUrl = "https://accounts.google.com/o/oauth2/v2/auth";
    private const string GoogleTokenUrl = "https://oauth2.googleapis.com/token";
    private const string GoogleUserInfoUrl = "https://www.googleapis.com/oauth2/v3/userinfo";
    private const string GoogleScopes = "openid email profile";
    private const string GitHubAuthorizeUrl = "https://github.com/login/oauth/authorize";
    private const string GitHubTokenUrl = "https://github.com/login/oauth/access_token";
    private const string GitHubUserUrl = "https://api.github.com/user";
    private const string GitHubEmailsUrl = "https://api.github.com/user/emails";
    private const string GitHubScopes = "read:user user:email";
    private const string UserAgent = "TerraScale";
    private const int MaxUpstreamBodyBytes = 1024 * 1024;

    private static readonly TimeSpan UpstreamTimeout = TimeSpan.FromSeconds(10);

    private readonly record struct UpstreamPayload(byte[] Body);

    private readonly union UpstreamFetchOutcome(UpstreamPayload, SocialUpstreamFailure);

    public SocialProviderOutcome ResolveProvider(string provider) =>
        provider switch
        {
            Google => Ready(Google, config.Google),
            GitHub => Ready(GitHub, config.GitHub),
            _ => new SocialProviderUnsupported(provider),
        };

    public string CallbackUrl(string provider) => $"{config.PublicUrl}/auth/social/{Uri.EscapeDataString(provider)}/callback";

    public SocialAuthorizationUrlOutcome BuildAuthorizationUrl(string provider, string state, string codeChallenge, string redirectUri)
    {
        var resolved = ResolveProvider(provider);
        return resolved switch
        {
            SocialProviderReady ready => AuthorizationUrl(ready, state, codeChallenge, redirectUri),
            SocialProviderUnsupported unsupported => unsupported,
            SocialProviderNotConfigured notConfigured => notConfigured,
        };
    }

    public async ValueTask<SocialProfileOutcome> ExchangeCodeAndFetchProfileAsync(
        string provider,
        string code,
        string codeVerifier,
        string redirectUri,
        CancellationToken cancellationToken)
    {
        var resolved = ResolveProvider(provider);
        return resolved switch
        {
            SocialProviderReady ready => await ExchangeAsync(ready, code, codeVerifier, redirectUri, cancellationToken),
            SocialProviderUnsupported unsupported => unsupported,
            SocialProviderNotConfigured notConfigured => notConfigured,
        };
    }

    internal ValueTask<SocialProfileOutcome> ExchangeAsync(
        SocialProviderReady ready, string code, string codeVerifier, string redirectUri, CancellationToken cancellationToken) =>
        ready.Provider == Google
            ? ExchangeGoogleAsync(ready.Settings, code, codeVerifier, redirectUri, cancellationToken)
            : ExchangeGitHubAsync(ready.Settings, code, codeVerifier, redirectUri, cancellationToken);

    private static SocialProviderOutcome Ready(string provider, SocialProviderConfig settings) =>
        settings.IsConfigured ? new SocialProviderReady(provider, settings) : new SocialProviderNotConfigured(provider);

    internal static string AuthorizationUrl(SocialProviderReady ready, string state, string codeChallenge, string redirectUri)
    {
        var isGoogle = ready.Provider == Google;
        return QueryHelpers.AddQueryString(
            isGoogle ? GoogleAuthorizeUrl : GitHubAuthorizeUrl,
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["client_id"] = ready.Settings.ClientId,
                ["redirect_uri"] = redirectUri,
                ["response_type"] = "code",
                ["scope"] = isGoogle ? GoogleScopes : GitHubScopes,
                ["state"] = state,
                ["code_challenge"] = codeChallenge,
                ["code_challenge_method"] = AuthStore.PkceMethod,
            });
    }

    private async ValueTask<SocialProfileOutcome> ExchangeGoogleAsync(
        SocialProviderConfig settings,
        string code,
        string codeVerifier,
        string redirectUri,
        CancellationToken cancellationToken)
    {
        var client = httpClientFactory.CreateClient(nameof(SocialAuthAdapter));
        using var tokenRequest = TokenRequest(GoogleTokenUrl, settings, code, codeVerifier, redirectUri);
        var fetched = await FetchAsync(client, tokenRequest, Google, cancellationToken);
        return fetched switch
        {
            UpstreamPayload payload => await FetchGoogleProfileAsync(
                client,
                Deserialize<GoogleTokenResponse>(payload.Body),
                cancellationToken),
            SocialUpstreamFailure failure => failure,
        };
    }

    private static async ValueTask<SocialProfileOutcome> FetchGoogleProfileAsync(
        HttpClient client,
        GoogleTokenResponse? token,
        CancellationToken cancellationToken)
    {
        if (token is not { AccessToken: { Length: > 0 } accessToken } || accessToken.Any(static c => c is < '!' or > '~'))
        {
            return new SocialUpstreamFailure(Google, "Token response did not include a valid access token.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, GoogleUserInfoUrl);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Accept.ParseAdd("application/json");
        var fetched = await FetchAsync(client, request, Google, cancellationToken);
        return fetched switch
        {
            UpstreamPayload payload => ToGoogleProfile(Deserialize<GoogleUserInfoResponse>(payload.Body)),
            SocialUpstreamFailure failure => failure,
        };
    }

    private static SocialProfileOutcome ToGoogleProfile(GoogleUserInfoResponse? info) =>
        info is { Subject: { Length: > 0 } subject, Email: { Length: > 0 } email } && email.Contains('@', StringComparison.Ordinal)
            ? new SocialUserProfile(Google, subject, email, info.EmailVerified == true, info.Name is { Length: > 0 } name ? name : email.Split('@')[0])
            : new SocialUpstreamFailure(Google, "Userinfo response is missing the subject or email.");

    private async ValueTask<SocialProfileOutcome> ExchangeGitHubAsync(
        SocialProviderConfig settings,
        string code,
        string codeVerifier,
        string redirectUri,
        CancellationToken cancellationToken)
    {
        var client = httpClientFactory.CreateClient(nameof(SocialAuthAdapter));
        using var tokenRequest = TokenRequest(GitHubTokenUrl, settings, code, codeVerifier, redirectUri);
        var fetched = await FetchAsync(client, tokenRequest, GitHub, cancellationToken);
        return fetched switch
        {
            UpstreamPayload payload => await FetchGitHubUserAsync(
                client,
                Deserialize<GitHubTokenResponse>(payload.Body),
                cancellationToken),
            SocialUpstreamFailure failure => failure,
        };
    }

    private static async ValueTask<SocialProfileOutcome> FetchGitHubUserAsync(
        HttpClient client,
        GitHubTokenResponse? token,
        CancellationToken cancellationToken)
    {
        if (token is { ErrorCode.Length: > 0 })
        {
            return new SocialUpstreamFailure(GitHub, "GitHub rejected the authorization code.");
        }
        if (token is not { AccessToken: { Length: > 0 } accessToken } || accessToken.Any(static c => c is < '!' or > '~'))
        {
            return new SocialUpstreamFailure(GitHub, "Token response did not include a valid access token.");
        }

        using var request = GitHubApiRequest(GitHubUserUrl, accessToken);
        var fetched = await FetchAsync(client, request, GitHub, cancellationToken);
        return fetched switch
        {
            UpstreamPayload payload => await FetchGitHubEmailsAsync(
                client,
                accessToken,
                Deserialize<GitHubUserResponse>(payload.Body),
                cancellationToken),
            SocialUpstreamFailure failure => failure,
        };
    }

    private static async ValueTask<SocialProfileOutcome> FetchGitHubEmailsAsync(
        HttpClient client,
        string accessToken,
        GitHubUserResponse? user,
        CancellationToken cancellationToken)
    {
        if (user is not { Id: { } id })
        {
            return new SocialUpstreamFailure(GitHub, "User response did not include an id.");
        }

        using var request = GitHubApiRequest(GitHubEmailsUrl, accessToken);
        var fetched = await FetchAsync(client, request, GitHub, cancellationToken);
        return fetched switch
        {
            UpstreamPayload payload => ToGitHubProfile(
                id.ToString(CultureInfo.InvariantCulture),
                user,
                Deserialize<GitHubEmailResponse[]>(payload.Body)),
            SocialUpstreamFailure failure => failure,
        };
    }

    private static SocialProfileOutcome ToGitHubProfile(string providerUserId, GitHubUserResponse user, GitHubEmailResponse[]? emails)
    {
        var primary = emails?.FirstOrDefault(static entry => entry is { Primary: true, Email.Length: > 0 });
        if (primary is not { Email: { } email } || !email.Contains('@', StringComparison.Ordinal))
        {
            return new SocialUpstreamFailure(GitHub, "GitHub account has no primary email address.");
        }

        var name = user.Name is { Length: > 0 } displayName
            ? displayName
            : user.Login is { Length: > 0 } login ? login : email.Split('@')[0];
        return new SocialUserProfile(GitHub, providerUserId, email, primary.Verified, name);
    }

    private static HttpRequestMessage TokenRequest(
        string tokenUrl,
        SocialProviderConfig settings,
        string code,
        string codeVerifier,
        string redirectUri)
    {
        KeyValuePair<string?, string?>[] form =
        [
            new("client_id", settings.ClientId),
            new("client_secret", settings.ClientSecret),
            new("code", code),
            new("code_verifier", codeVerifier),
            new("grant_type", "authorization_code"),
            new("redirect_uri", redirectUri),
        ];
        var request = new HttpRequestMessage(HttpMethod.Post, tokenUrl)
        {
            Content = new FormUrlEncodedContent(form),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.UserAgent.ParseAdd(UserAgent);
        return request;
    }

    private static HttpRequestMessage GitHubApiRequest(string url, string accessToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.UserAgent.ParseAdd(UserAgent);
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        return request;
    }

    private static async ValueTask<UpstreamFetchOutcome> FetchAsync(
        HttpClient client,
        HttpRequestMessage request,
        string provider,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(UpstreamTimeout);
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                return new SocialUpstreamFailure(provider, "The provider rejected the request.");
            }
            if (response.Content.Headers.ContentLength is > MaxUpstreamBodyBytes)
            {
                return new SocialUpstreamFailure(provider, "Provider response exceeded the 1 MiB limit.");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            return await ReadBoundedAsync(stream, provider, timeout.Token);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            return new SocialUpstreamFailure(provider, "Could not complete the provider request.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new SocialUpstreamFailure(provider, "Provider request timed out.");
        }
    }

    private static async ValueTask<UpstreamFetchOutcome> ReadBoundedAsync(Stream stream, string provider, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken);
            if (read == 0)
            {
                return new UpstreamPayload(buffer.ToArray());
            }
            if (buffer.Length + read > MaxUpstreamBodyBytes)
            {
                return new SocialUpstreamFailure(provider, "Provider response exceeded the 1 MiB limit.");
            }

            buffer.Write(chunk, 0, read);
        }
    }

    private static T? Deserialize<T>(byte[] body)
        where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(body, ServerJson.Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
