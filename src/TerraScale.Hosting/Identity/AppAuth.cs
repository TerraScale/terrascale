using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Primitives;

namespace TerraScale.Hosting;

public sealed record AuthorizeRedirect(string Location);
public sealed record AuthorizeLogin(string Location);
public readonly union AuthorizeOutcome(AuthorizeRedirect, AuthorizeLogin, HostingError);

public sealed partial class AppAuth(
    AppAuthClients clients,
    AppAuthGrants grants,
    AppAuthKeys keys,
    AppIdentity identity,
    AppAuthLogouts logouts,
    AppAuthLogoutSignal signal,
    TimeProvider time)
{
    public const string AuthorizePath = "/_auth/authorize";
    public const int CodeSeconds = 60;
    public const int AccessSeconds = 600;
    private const long SessionSeconds = AppIdentity.LifetimeDays * 86400L;
    private const int MarkerSeconds = 900;
    private const int MaxState = 1500;
    private const int MaxAgeLimit = 10 * 366 * 24 * 3600;
    private static readonly SearchValues<char> UrlSafe = SearchValues.Create(
        "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_");
    private static readonly string[] Prompts = ["none", "login", "consent", "select_account"];
    private static readonly string[] Ordered =
        ["client_id", "redirect_uri", "response_type", "scope", "state", "nonce", "code_challenge", "code_challenge_method", "response_mode", "prompt", "max_age", "ui_locales"];

    private sealed record AuthorizeRequest(
        StoredAuthClient Client,
        string RedirectUri,
        string State,
        string Nonce,
        string Challenge,
        string Scope,
        bool PromptNone,
        bool PromptLogin,
        long? MaxAge,
        string Normalized,
        long? LoginAt,
        bool Portuguese);

    private sealed record AuthorizeError(string RedirectUri, string? State, string Error, string Description);

    private readonly union AuthorizeParse(AuthorizeRequest, AuthorizeError, HostingError);

    public string Issuer(AppKey key) => clients.Issuer(key);

    public bool IsIssuerHost(AppKey key, string host) => clients.IsCanonical(key, host);

    public async ValueTask<bool?> EnabledAsync(AppKey key, CancellationToken ct) =>
        await clients.ListAsync(key, ct) switch
        {
            AppAuthClientList list => list.Items.Count > 0,
            HostingError => null,
        };

    public Dictionary<string, object> Discovery(AppKey key)
    {
        var issuer = Issuer(key);
        return new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["issuer"] = issuer,
            ["authorization_endpoint"] = issuer + "/authorize",
            ["token_endpoint"] = issuer + "/token",
            ["userinfo_endpoint"] = issuer + "/userinfo",
            ["jwks_uri"] = issuer + "/jwks",
            ["revocation_endpoint"] = issuer + "/revoke",
            ["introspection_endpoint"] = issuer + "/introspect",
            ["scopes_supported"] = AppAuthClients.SupportedScopes,
            ["response_types_supported"] = new[] { "code" },
            ["response_modes_supported"] = new[] { "query" },
            ["grant_types_supported"] = new[] { "authorization_code", "refresh_token" },
            ["subject_types_supported"] = new[] { "public" },
            ["id_token_signing_alg_values_supported"] = new[] { AppAuthKeys.Algorithm },
            ["token_endpoint_auth_methods_supported"] = new[] { "client_secret_basic", "client_secret_post" },
            ["revocation_endpoint_auth_methods_supported"] = new[] { "client_secret_basic", "client_secret_post" },
            ["introspection_endpoint_auth_methods_supported"] = new[] { "client_secret_basic", "client_secret_post" },
            ["code_challenge_methods_supported"] = new[] { "S256" },
            ["prompt_values_supported"] = Prompts,
            ["backchannel_logout_supported"] = true,
            ["backchannel_logout_session_supported"] = true,
            ["claims_supported"] = new[] { "iss", "sub", "aud", "exp", "iat", "auth_time", "nonce", "sid", "email", "email_verified" },
            ["ui_locales_supported"] = new[] { "en", "pt-BR" },
            ["authorization_response_iss_parameter_supported"] = true,
            ["claims_parameter_supported"] = false,
            ["request_parameter_supported"] = false,
            ["request_uri_parameter_supported"] = false,
        };
    }

    public async ValueTask<AuthJwksResult> JwksAsync(AppKey key, CancellationToken ct) =>
        await keys.RingAsync(key, ct) switch
        {
            AppKeyRing ring => new AuthJwks(new Dictionary<string, object>(StringComparer.Ordinal) { ["keys"] = keys.Published(ring) }),
            HostingError error => error,
        };

    public async ValueTask<string?> FormActionAsync(AppKey key, string page, CancellationToken ct)
    {
        if (!page.StartsWith(AuthorizePath + "?", StringComparison.Ordinal))
        {
            return null;
        }

        var query = QueryHelpers.ParseQuery(page[AuthorizePath.Length..]);
        if (Single(query, "client_id") is not { } clientId || Single(query, "redirect_uri") is not { } redirect)
        {
            return null;
        }

        return await clients.LoadAsync(key, clientId, ct) switch
        {
            StoredAuthClient stored when stored.Client.RedirectUris.Contains(redirect, StringComparer.Ordinal)
                && Uri.TryCreate(redirect, UriKind.Absolute, out var uri) => uri.GetLeftPart(UriPartial.Authority),
            StoredAuthClient or HostingError => null,
        };
    }

    public async ValueTask<AuthorizeOutcome> AuthorizeAsync(AppKey key, IQueryCollection query, string token, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        var parsed = await ParseAsync(key, query, ct);
        if (parsed is not AuthorizeRequest request)
        {
            return parsed switch
            {
                AuthorizeError error => Fail(key, error),
                HostingError error => error,
                AuthorizeRequest => HostingError.Storage(),
            };
        }

        var session = await identity.ResolveSessionAsync(key, token, ct);
        if (session is HostingError failure)
        {
            return failure;
        }

        var now = time.GetUtcNow().ToUnixTimeSeconds();
        var current = session switch
        {
            AppSession item => item,
            AppSignedOut or HostingError => null,
        };
        var authTime = current?.AuthTime.ToUnixTimeSeconds() ?? 0;
        var fresh = request.LoginAt is { } loginAt && authTime >= loginAt;
        var stale = !fresh && (request.PromptLogin || request.MaxAge is { } maxAge && (maxAge == 0 || now - authTime > maxAge));
        if (current is null || stale)
        {
            return request.PromptNone
                ? Fail(key, new AuthorizeError(request.RedirectUri, request.State, "login_required", "The user must sign in."))
                : Login(key, request, now);
        }

        return await IssueCodeAsync(key, request, current, authTime, ct);
    }

    private async ValueTask<AuthorizeOutcome> IssueCodeAsync(AppKey key, AuthorizeRequest request, AppSession session, long authTime, CancellationToken ct)
    {
        var id = RandomNumberGenerator.GetHexString(32, lowercase: true);
        var code = id + "." + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var data = new AuthGrantData(session.Account, session.SessionId, request.Scope, request.Nonce, request.RedirectUri, request.Challenge, authTime, Hash(code));
        var grant = new AuthGrant(id, request.Client.Client.Id, session.User.Id, AppAuthGrants.CodeState,
            time.GetUtcNow().ToUnixTimeSeconds() + CodeSeconds, data, default);
        return await grants.InsertAsync(key, grant, ct) switch
        {
            HostingSuccess => new AuthorizeRedirect(Append(request.RedirectUri, [("code", code), ("state", request.State), ("iss", Issuer(key))])),
            HostingError error => error,
        };
    }

    private AuthorizeOutcome Login(AppKey key, AuthorizeRequest request, long now)
    {
        var marked = request.Normalized + "&ts_login=" + now.ToString(CultureInfo.InvariantCulture);
        var page = AuthorizePath + "?" + marked + "&ts_sig=" + Base64Url.EncodeToString(keys.Mac(key, "login", marked));
        if (!AppValidation.IsPageUrl(page))
        {
            return Fail(key, new AuthorizeError(request.RedirectUri, request.State, "invalid_request", "The authorization request is too long."));
        }

        var language = request.Portuguese ? "&lang=pt-BR" : "";
        return new AuthorizeLogin("/_auth/login?page=" + Uri.EscapeDataString(page) + language);
    }

    private AuthorizeOutcome Fail(AppKey key, AuthorizeError error)
    {
        List<(string, string)> fields = [("error", error.Error), ("error_description", error.Description)];
        if (error.State is { } state)
        {
            fields.Add(("state", state));
        }

        fields.Add(("iss", Issuer(key)));
        return new AuthorizeRedirect(Append(error.RedirectUri, fields));
    }

    private async ValueTask<AuthorizeParse> ParseAsync(AppKey key, IQueryCollection query, CancellationToken ct)
    {
        if (Single(query, "client_id") is not { } clientId)
        {
            return InvalidClient("Supply one registered client_id.");
        }

        var loaded = await clients.LoadAsync(key, clientId, ct);
        if (loaded is not StoredAuthClient client)
        {
            return loaded switch
            {
                HostingError { Status: 404 } => InvalidClient("The client_id is not registered for this app."),
                HostingError error => error,
                StoredAuthClient => HostingError.Storage(),
            };
        }

        if (Single(query, "redirect_uri") is not { } redirect || !client.Client.RedirectUris.Contains(redirect, StringComparer.Ordinal))
        {
            return InvalidClient("The redirect_uri does not exactly match a registered redirect URI.");
        }

        var state = Single(query, "state") is { Length: >= 1 and <= MaxState } candidate && !candidate.Any(char.IsControl) ? candidate : null;
        AuthorizeError Reject(string error, string description) => new(redirect, state, error, description);
        if (query.Any(static pair => pair.Value.Count != 1))
        {
            return Reject("invalid_request", "Send each parameter once.");
        }

        if (query.ContainsKey("request") || query.ContainsKey("request_uri"))
        {
            return Reject(query.ContainsKey("request") ? "request_not_supported" : "request_uri_not_supported", "Send the parameters in the query.");
        }

        if (Single(query, "response_type") != "code")
        {
            return Reject("unsupported_response_type", "Use response_type=code.");
        }

        if (Single(query, "response_mode") is { } mode && mode != "query")
        {
            return Reject("invalid_request", "Use response_mode=query.");
        }

        var scopes = (Single(query, "scope") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal).ToArray();
        if (!scopes.Contains("openid", StringComparer.Ordinal) || !scopes.All(scope => client.Client.Scopes.Contains(scope, StringComparer.Ordinal)))
        {
            return Reject("invalid_scope", "Request openid plus scopes allowed for this client.");
        }

        if (state is null)
        {
            return Reject("invalid_request", "Supply a state of 1 to 1500 characters.");
        }

        if (Single(query, "nonce") is not { Length: >= 1 and <= 256 } nonce || nonce.Any(char.IsControl))
        {
            return Reject("invalid_request", "Supply a nonce of 1 to 256 characters.");
        }

        if (Single(query, "code_challenge_method") != "S256"
            || Single(query, "code_challenge") is not { Length: 43 } challenge || challenge.AsSpan().ContainsAnyExcept(UrlSafe))
        {
            return Reject("invalid_request", "PKCE with code_challenge_method=S256 is required.");
        }

        var prompt = (Single(query, "prompt") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (!prompt.All(value => Prompts.Contains(value, StringComparer.Ordinal)) || prompt.Contains("none") && prompt.Length > 1)
        {
            return Reject("invalid_request", "Use prompt=none alone, or any of login, consent and select_account.");
        }

        long? maxAge = null;
        if (Single(query, "max_age") is { } age)
        {
            if (!long.TryParse(age, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) || seconds > MaxAgeLimit)
            {
                return Reject("invalid_request", "Use a max_age in whole seconds.");
            }

            maxAge = seconds;
        }

        if (Single(query, "ui_locales") is { Length: > 64 })
        {
            return Reject("invalid_request", "Use ui_locales of up to 64 characters.");
        }

        var normalized = string.Join('&', Ordered
            .Select(name => (name, value: Single(query, name)))
            .Where(static pair => pair.value is not null)
            .Select(static pair => pair.name + "=" + Uri.EscapeDataString(pair.value!)));
        var portuguese = (Single(query, "ui_locales") ?? "").Split(' ').Any(static tag => tag.StartsWith("pt", StringComparison.OrdinalIgnoreCase));
        return new AuthorizeRequest(client, redirect, state, nonce, challenge, string.Join(' ', scopes), prompt.Contains("none"),
            prompt.Contains("login") || prompt.Contains("select_account"), maxAge, normalized, Marker(key, query, normalized), portuguese);
    }

    private long? Marker(AppKey key, IQueryCollection query, string normalized)
    {
        if (Single(query, "ts_login") is not { } login || Single(query, "ts_sig") is not { } signature
            || !long.TryParse(login, NumberStyles.None, CultureInfo.InvariantCulture, out var at))
        {
            return null;
        }

        var expected = keys.Mac(key, "login", normalized + "&ts_login=" + login);
        Span<byte> presented = stackalloc byte[64];
        var now = time.GetUtcNow().ToUnixTimeSeconds();
        return Base64Url.TryDecodeFromChars(signature, presented, out var written) && written == expected.Length
            && CryptographicOperations.FixedTimeEquals(presented[..written], expected) && at <= now && now - at <= MarkerSeconds
                ? at
                : null;
    }

    private static HostingError InvalidClient(string message) => new(400, "invalid_client", message);

    private static string? Single(IQueryCollection query, string name) =>
        query.TryGetValue(name, out var values) && values.Count == 1 ? values[0] : null;

    private static string? Single(Dictionary<string, StringValues> query, string name) =>
        query.TryGetValue(name, out var values) && values.Count == 1 ? values[0] : null;

    private static string Append(string uri, IEnumerable<(string Name, string Value)> fields)
    {
        var builder = new StringBuilder(uri);
        var separator = uri.Contains('?', StringComparison.Ordinal) ? '&' : '?';
        foreach (var (name, value) in fields)
        {
            builder.Append(separator).Append(name).Append('=').Append(Uri.EscapeDataString(value));
            separator = '&';
        }

        return builder.ToString();
    }

    private static string Hash(string value) => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
