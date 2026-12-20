using System.Buffers.Text;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale.Sdk;

public sealed class AppAuthIssuerClient : IDisposable
{
    public const string DefaultScope = "openid profile email";
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string _issuer;
    private readonly string _clientId;
    private readonly string _clientSecret;

    public AppAuthIssuerClient(Uri issuer, string clientId, string clientSecret, HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(issuer);
        ArgumentException.ThrowIfNullOrEmpty(clientId);
        ArgumentException.ThrowIfNullOrEmpty(clientSecret);
        if (!issuer.IsAbsoluteUri || issuer.Query.Length != 0 || issuer.Fragment.Length != 0)
        {
            throw new ArgumentException("Use the absolute issuer URL from the client registration.", nameof(issuer));
        }

        _issuer = issuer.AbsoluteUri.TrimEnd('/');
        _clientId = clientId;
        _clientSecret = clientSecret;
        _ownsHttp = httpClient is null;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
    }

    public string Issuer => _issuer;

    public string ClientId => _clientId;

    public AppAuthAuthorization CreateAuthorization(Uri redirectUri, string scope = DefaultScope, string? prompt = null, int? maxAge = null, string? uiLocales = null)
    {
        ArgumentNullException.ThrowIfNull(redirectUri);
        ArgumentException.ThrowIfNullOrEmpty(scope);
        ArgumentOutOfRangeException.ThrowIfNegative(maxAge ?? 0);
        var verifier = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(48));
        var state = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(24));
        var nonce = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(24));
        var challenge = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var query = new List<KeyValuePair<string, string>>
        {
            new("client_id", _clientId),
            new("redirect_uri", redirectUri.OriginalString),
            new("response_type", "code"),
            new("response_mode", "query"),
            new("scope", scope),
            new("state", state),
            new("nonce", nonce),
            new("code_challenge", challenge),
            new("code_challenge_method", "S256"),
        };
        if (prompt is { Length: > 0 })
        {
            query.Add(new("prompt", prompt));
        }

        if (maxAge is { } age)
        {
            query.Add(new("max_age", age.ToString(CultureInfo.InvariantCulture)));
        }

        if (uiLocales is { Length: > 0 })
        {
            query.Add(new("ui_locales", uiLocales));
        }

        var encoded = string.Join('&', query.Select(static pair => $"{pair.Key}={Uri.EscapeDataString(pair.Value)}"));
        return new AppAuthAuthorization(new Uri($"{_issuer}/authorize?{encoded}"), state, nonce, verifier);
    }

    public async Task<AppAuthDiscoveryOutcome> DiscoverAsync(CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{_issuer}/.well-known/openid-configuration");
        var (value, failure) = await SendAsync(request, SdkWireJsonContext.Default.AppAuthDiscovery, cancellationToken).ConfigureAwait(false);
        return failure is { } error ? error : value!;
    }

    public async Task<AppAuthTokenOutcome> ExchangeCodeAsync(string code, Uri redirectUri, string codeVerifier, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(code);
        ArgumentNullException.ThrowIfNull(redirectUri);
        ArgumentException.ThrowIfNullOrEmpty(codeVerifier);
        using var request = ClientRequest("token", [
            new("grant_type", "authorization_code"),
            new("code", code),
            new("redirect_uri", redirectUri.OriginalString),
            new("code_verifier", codeVerifier),
        ]);
        var (value, failure) = await SendAsync(request, SdkWireJsonContext.Default.AppAuthTokens, cancellationToken).ConfigureAwait(false);
        return failure is { } error ? error : value!;
    }

    public async Task<AppAuthTokenOutcome> RefreshAsync(string refreshToken, string? scope = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(refreshToken);
        List<KeyValuePair<string, string>> fields = [new("grant_type", "refresh_token"), new("refresh_token", refreshToken)];
        if (scope is { Length: > 0 })
        {
            fields.Add(new("scope", scope));
        }

        using var request = ClientRequest("token", [.. fields]);
        var (value, failure) = await SendAsync(request, SdkWireJsonContext.Default.AppAuthTokens, cancellationToken).ConfigureAwait(false);
        return failure is { } error ? error : value!;
    }

    public async Task<AppAuthUserInfoOutcome> GetUserInfoAsync(string accessToken, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(accessToken);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{_issuer}/userinfo");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var (value, failure) = await SendAsync(request, SdkWireJsonContext.Default.AppAuthUserInfo, cancellationToken).ConfigureAwait(false);
        return failure is { } error ? error : value!;
    }

    public async Task<AppAuthIntrospectionOutcome> IntrospectAsync(string token, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(token);
        using var request = ClientRequest("introspect", [new("token", token)]);
        var (value, failure) = await SendAsync(request, SdkWireJsonContext.Default.AppAuthIntrospection, cancellationToken).ConfigureAwait(false);
        return failure is { } error ? error : value!;
    }

    public async Task<AppAuthRevokeOutcome> RevokeAsync(string token, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(token);
        using var request = ClientRequest("revoke", [new("token", token)]);
        var (_, failure) = await SendAsync(request, SdkWireJsonContext.Default.AppAuthProtocolError, cancellationToken).ConfigureAwait(false);
        return failure is { } error ? error : new AppAuthRevoked();
    }

    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }

    private HttpRequestMessage ClientRequest(string endpoint, KeyValuePair<string, string>[] fields)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"{_issuer}/{endpoint}")
        {
            Content = new FormUrlEncodedContent(fields),
        };
        var credentials = $"{Uri.EscapeDataString(_clientId)}:{Uri.EscapeDataString(_clientSecret)}";
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials)));
        return request;
    }

    private async Task<(T? Value, ApiFailure? Failure)> SendAsync<T>(HttpRequestMessage request, JsonTypeInfo<T> type, CancellationToken cancellationToken)
        where T : class
    {
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                return JsonSerializer.Deserialize(body, type) is { } value
                    ? (value, null)
                    : (null, new UnexpectedResponse((int)response.StatusCode, "invalid_response", "The issuer returned an empty response."));
            }

            var error = body.Length == 0 ? null : TryRead(body);
            var retry = response.Headers.RetryAfter?.Delta is { } delta ? (int?)Math.Ceiling(delta.TotalSeconds) : null;
            return (null, Failure(response.StatusCode, error?.Error ?? "issuer_error", error?.Description ?? response.ReasonPhrase ?? "The issuer rejected the request.", retry));
        }
        catch (HttpRequestException exception)
        {
            return (null, new TransportFailure(exception.Message));
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, new RequestTimedOut("The issuer did not respond in time."));
        }
        catch (JsonException)
        {
            return (null, new UnexpectedResponse(200, "invalid_response", "The issuer returned malformed JSON."));
        }
    }

    private static AppAuthProtocolError? TryRead(byte[] body)
    {
        try
        {
            return JsonSerializer.Deserialize(body, SdkWireJsonContext.Default.AppAuthProtocolError);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ApiFailure Failure(HttpStatusCode status, string code, string message, int? retryAfter) => (int)status switch
    {
        400 or 422 => new ValidationFailed(code, message, null, (int)status),
        401 => new Unauthorized(code, message),
        403 => new Forbidden(code, message),
        404 => new NotFound(code, message),
        409 => new Conflict(code, message),
        413 => new PayloadTooLarge(code, message),
        429 => new RateLimited(code, message, retryAfter),
        503 => new ServiceUnavailable(code, message, retryAfter),
        >= 500 => new ServerFailure((int)status, code, message),
        _ => new UnexpectedResponse((int)status, code, message),
    };
}
