using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Files;

public sealed record FileLinkClaims(
    [property: JsonPropertyName("p")] string ProjectId,
    [property: JsonPropertyName("b")] string Bucket,
    [property: JsonPropertyName("k")] string Key,
    [property: JsonPropertyName("m")] string Method,
    [property: JsonPropertyName("i")] long IssuedAt,
    [property: JsonPropertyName("e")] long ExpiresAt,
    [property: JsonPropertyName("a")] string KeyId,
    [property: JsonPropertyName("t")] string? ContentType = null,
    [property: JsonPropertyName("n")] long? MaxBytes = null,
    [property: JsonPropertyName("o")] bool CreateOnly = false,
    [property: JsonPropertyName("tid")] string? TenantId = null)
{
    [JsonIgnore]
    public ApiKeyScopes Scope => HttpMethods.IsPut(Method) ? ApiKeyScopes.FilesWrite : ApiKeyScopes.FilesRead;
}

public readonly record struct FileLinkRefused(string Code, string Reason);

public readonly union FileLinkOutcome(FileLinkClaims, FileLinkRefused);

public sealed class FileLinks(CryptoService crypto, TimeProvider timeProvider)
{
    public const string QueryKey = "signature";

    private const int MaxTokenLength = 6144;
    private const string ClaimsItem = "ts.files.link";

    private static readonly JsonSerializerOptions ClaimsJson = new(ServerJson.Options) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static bool IsPresent(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.QueryString.Value is { Length: > 1 } query
            && query.Contains(QueryKey, StringComparison.OrdinalIgnoreCase)
            && request.Path.Value?.Contains("/buckets/", StringComparison.OrdinalIgnoreCase) is true
            && request.Query.ContainsKey(QueryKey);
    }

    public string Sign(FileLinkClaims claims)
    {
        ArgumentNullException.ThrowIfNull(claims);
        var payload = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(claims, ClaimsJson));
        return $"{payload}.{Base64Url.EncodeToString(crypto.SignFileLink(Encoding.ASCII.GetBytes(payload)))}";
    }

    public static bool TryRead(HttpContext context, out string token)
    {
        ArgumentNullException.ThrowIfNull(context);
        token = string.Empty;
        if (!context.Request.QueryString.HasValue
            || context.GetEndpoint()?.Metadata.GetMetadata<FileRouteMetadata>() is null
            || !context.Request.Query.TryGetValue(QueryKey, out var values)
            || values.Count != 1)
        {
            return false;
        }

        token = values[0] ?? string.Empty;
        return token.Length > 0;
    }

    public FileLinkOutcome Verify(HttpContext context, string token)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(token);
        var dot = token.IndexOf('.', StringComparison.Ordinal);
        if (token.Length > MaxTokenLength || dot <= 0
            || !CryptoService.TryBase64UrlDecode(token[(dot + 1)..], out var signature)
            || !CryptographicOperations.FixedTimeEquals(crypto.SignFileLink(Encoding.UTF8.GetBytes(token[..dot])), signature)
            || !CryptoService.TryBase64UrlDecode(token[..dot], out var payload)
            || JsonSerializer.Deserialize<FileLinkClaims>(payload, ClaimsJson) is not { } claims)
        {
            return new FileLinkRefused("link_invalid", "This link is not valid.");
        }

        if (claims.ExpiresAt <= timeProvider.GetUtcNow().ToUnixTimeSeconds())
        {
            return new FileLinkRefused("link_expired", "This link has expired.");
        }

        var method = context.Request.Method;
        var methodMatches = HttpMethods.Equals(method, claims.Method) || (HttpMethods.IsHead(method) && HttpMethods.IsGet(claims.Method));
        if (!methodMatches || !Matches(context, "projectId", claims.ProjectId)
            || !Matches(context, "tenantId", claims.TenantId)
            || !Matches(context, "bucket", claims.Bucket) || !Matches(context, "key", claims.Key))
        {
            return new FileLinkRefused("link_mismatch", "This link is for another method, bucket or object.");
        }

        context.Items[ClaimsItem] = claims;
        return claims;
    }

    public static FileLinkClaims? Applied(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Items.TryGetValue(ClaimsItem, out var value) ? value as FileLinkClaims : null;
    }

    private static bool Matches(HttpContext context, string name, string? expected) =>
        string.Equals(context.Request.RouteValues[name] as string, expected, StringComparison.Ordinal);
}

public sealed class FileLinkCorsMiddleware(RequestDelegate next)
{
    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var request = context.Request;
        if (request.Headers.Origin.Count == 0 || !FileLinks.IsPresent(request))
        {
            return next(context);
        }

        if (HttpMethods.IsOptions(request.Method))
        {
            var headers = context.Response.Headers;
            headers.AccessControlAllowOrigin = "*";
            headers.AccessControlAllowMethods = "GET, HEAD, PUT";
            headers.AccessControlAllowHeaders = "*";
            headers.AccessControlMaxAge = "600";
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        }

        context.Response.OnStarting(static state =>
        {
            var headers = ((HttpResponse)state).Headers;
            headers.AccessControlAllowOrigin = "*";
            headers.AccessControlExposeHeaders = string.Join(", ", HttpHardeningMiddleware.ExposedHeaders);
            return Task.CompletedTask;
        }, context.Response);
        return next(context);
    }
}
