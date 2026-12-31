using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.HttpResults;
using TerraScale.Hosting;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Identity;

internal sealed class TerraScaleOAuth(AuthStore clients, OidcKeyService keys, IHttpClientFactory factory, ServerConfig config, TimeProvider clock)
{
    internal const string HttpClientName = "hosted-terrascale-oauth";
    private const string CallbackPath = "/_auth/terrascale/callback";
    private static readonly HostingError Denied = new(401, "terrascale_sign_in_failed", "Sign in again.");
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    public async ValueTask<TerraScaleSignInResult> HandleAsync(HttpContext context, AppKey app, CancellationToken ct)
    {
        var request = context.Request;
        var callback = $"{request.Scheme}://{request.Host.ToUriComponent()}{request.PathBase.ToUriComponent()}{CallbackPath}";
        var cookie = AppWeb.SessionCookieName(request.IsHttps) + "-oauth-" + Hash(app.Id + callback)[..16];
        var options = new CookieOptions { HttpOnly = true, Secure = request.IsHttps, SameSite = SameSiteMode.Lax, MaxAge = Lifetime, Path = "/" };
        var query = request.Query;
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        if (request.Path != CallbackPath)
        {
            var client = query["client_id"].ToString();
            var page = query["page"].ToString();
            if (page.Length == 0)
            {
                page = "/";
            }
            if (!AppUrlRules.IsPageUrl(page) || !RedirectHttpResult.IsLocalUrl(page) || page.Length > 512
                || !await RegisteredAsync(app, client, callback, ct))
            {
                return HostingError.Invalid("Register a public TerraScale OAuth client with this app callback.");
            }

            var verifier = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
            var state = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
            var flow = string.Create(CultureInfo.InvariantCulture, $"{now}.{client}.{state}.{verifier}.{Base64Url.EncodeToString(Encoding.UTF8.GetBytes(page))}");
            context.Response.Cookies.Append(cookie, flow, options);
            context.Response.Redirect($"{config.Oidc.Issuer}/oauth/authorize?response_type=code&client_id={Uri.EscapeDataString(client)}&redirect_uri={Uri.EscapeDataString(callback)}&scope=openid&state={state}&code_challenge={Hash(verifier)}&code_challenge_method=S256");
            return new TerraScaleRedirect();
        }

        var fields = request.Cookies[cookie]?.Split('.');
        context.Response.Cookies.Delete(cookie, options);
        if (fields is not [var timestamp, var clientId, var expected, var proof, var encodedPage]
            || !long.TryParse(timestamp, CultureInfo.InvariantCulture, out var started) || started > now || started < now - Lifetime.TotalSeconds
            || expected.Length != 43 || proof.Length != 43 || query["state"].ToString() != expected
            || query["code"].ToString() is not { Length: > 0 and <= 4096 } code
            || !string.Equals(query["iss"].ToString().TrimEnd('/'), config.Oidc.Issuer.TrimEnd('/'), StringComparison.Ordinal)
            || !Base64Url.IsValid(encodedPage) || !await RegisteredAsync(app, clientId, callback, ct))
        {
            return Denied;
        }

        var returnTo = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(encodedPage));
        if (!AppUrlRules.IsPageUrl(returnTo) || !RedirectHttpResult.IsLocalUrl(returnTo))
        {
            return Denied;
        }

        using var form = new FormUrlEncodedContent(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = clientId,
            ["redirect_uri"] = callback,
            ["code_verifier"] = proof,
            ["code"] = code,
        });
        try
        {
            using var http = factory.CreateClient(HttpClientName);
            using var reply = await http.PostAsync($"{config.Oidc.Issuer}/oauth/token", form, ct);
            if (!reply.IsSuccessStatusCode)
            {
                return Denied;
            }
            using var body = JsonDocument.Parse(await reply.Content.ReadAsByteArrayAsync(ct));
            if (!body.RootElement.TryGetProperty("access_token", out var token) || token.ValueKind != JsonValueKind.String)
            {
                return Denied;
            }
            return await keys.ValidateAccessTokenAsync(token.GetString()!, ct) switch
            {
                ValidatedOidcToken grant when grant.ClientId == clientId && OAuthScopes.Includes(grant.Scope, OAuthScopes.OpenId)
                    => new TerraScaleSubject(grant.Subject, returnTo),
                ValidatedOidcToken or InvalidOidcToken => Denied,
                SystemStorageError => HostingError.Storage(),
            };
        }
        catch (Exception error) when (error is HttpRequestException or JsonException || error is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return HostingError.Storage();
        }
    }

    private async ValueTask<bool> RegisteredAsync(AppKey app, string client, string callback, CancellationToken ct) =>
        client.Length is > 0 and <= 128 && await clients.GetOAuthClientByClientIdAsync(client, ct) switch
        {
            OAuthClientRecord record => record.Info.IsPublic && record.Info.ProjectId == app.ProjectId
                && OAuthScopes.Includes(record.Info.Scopes, OAuthScopes.OpenId)
                && record.Info.RedirectUris.Contains(callback, StringComparer.Ordinal),
            OAuthClientNotFound or SystemStorageError => false,
        };

    private static string Hash(string value) => Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
