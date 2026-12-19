using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.Features;

namespace TerraScale.Server.Infrastructure;

public sealed record EdgeReadTokenClaims(
    [property: JsonPropertyName("p")] string ProjectId,
    [property: JsonPropertyName("s")] string Scope,
    [property: JsonPropertyName("exp")] long ExpiresAt,
    [property: JsonPropertyName("sub")] string CallerId);

public readonly record struct EdgeReadTokenInvalid(string Code, string Reason);

public readonly union EdgeReadTokenOutcome(EdgeReadTokenClaims, EdgeReadTokenInvalid);

public readonly record struct IssuedEdgeReadToken(string Token, DateTimeOffset ExpiresAt, EdgeReadTokenClaims Claims);

public readonly record struct EdgeReadTokenDisabled(string Reason);

public readonly union EdgeReadTokenIssueOutcome(IssuedEdgeReadToken, EdgeReadTokenDisabled);

public readonly record struct EdgeAuthVerified(string ProjectId, string Path, long Timestamp);

public readonly record struct EdgeAuthInvalid(string Code, string Reason);

public readonly union EdgeAuthOutcome(EdgeAuthVerified, EdgeAuthInvalid);

public sealed class EdgeReadToken
{
    public const string Version = "v0";
    public const string ReadScope = "read";
    public const string EdgeAuthDomainPrefix = "edge-auth:v0";
    public const int DefaultEdgeAuthMaxSkewSeconds = 60;

    private const int MaxTokenLength = 4096;
    private const int MaxEdgeAuthLength = 256;
    private const int StackBufferLimit = 512;

    private static ReadOnlySpan<byte> EdgeAuthDomainPrefixUtf8 => "edge-auth:v0"u8;

    private static readonly SearchValues<char> LineBreakChars = SearchValues.Create("\r\n");

    private static readonly SearchValues<char> RawTargetCutChars = SearchValues.Create("?#");

    private readonly ServerConfig _config;
    private readonly TimeProvider _timeProvider;
    private readonly byte[]? _signingKey;

    public EdgeReadToken(ServerConfig config, TimeProvider timeProvider)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _signingKey = config.EdgeReadSigningKey is { Length: > 0 } key
            ? Encoding.UTF8.GetBytes(key)
            : null;
    }

    public bool IsConfigured => _signingKey is { Length: > 0 };

    internal TimeProvider TimeProvider => _timeProvider;

    internal static string RawRequestPath(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var rawTarget = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
        if (rawTarget is { Length: > 0 } && rawTarget[0] == '/')
        {
            var cut = rawTarget.AsSpan().IndexOfAny(RawTargetCutChars);
            return cut >= 0 ? rawTarget[..cut] : rawTarget;
        }

        return context.Request.Path.ToUriComponent();
    }

    public EdgeReadTokenIssueOutcome Issue(
        string projectId,
        string callerId,
        string scope = ReadScope,
        TimeSpan? lifetime = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        ArgumentException.ThrowIfNullOrEmpty(callerId);
        ArgumentException.ThrowIfNullOrEmpty(scope);

        var effectiveLifetime = lifetime ?? TimeSpan.FromSeconds(_config.EdgeReadTokenTtlSeconds);
        if (effectiveLifetime <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(lifetime), "Edge read token lifetime must be positive.");
        }

        if (_signingKey is not { Length: > 0 } key)
        {
            return new EdgeReadTokenDisabled("Edge read token signing key is not configured.");
        }

        var expiresAtUnix = _timeProvider.GetUtcNow().Add(effectiveLifetime).ToUnixTimeSeconds();
        var claims = new EdgeReadTokenClaims(projectId, scope, expiresAtUnix, callerId);
        var payloadBytes = JsonSerializer.SerializeToUtf8Bytes(claims, ServerJson.Options);
        var signingInput = $"{Version}.{Base64Url.EncodeToString(payloadBytes)}";

        Span<byte> mac = stackalloc byte[HMACSHA256.HashSizeInBytes];
        ComputeTokenMac(key, signingInput, mac);
        var token = $"{signingInput}.{Base64Url.EncodeToString(mac)}";

        return new IssuedEdgeReadToken(token, DateTimeOffset.FromUnixTimeSeconds(expiresAtUnix), claims);
    }

    public EdgeReadTokenOutcome VerifyToken(
        string? token,
        string? expectedProjectId = null,
        string? requiredScope = null)
    {
        if (_signingKey is not { Length: > 0 } key)
        {
            return new EdgeReadTokenInvalid("edge_auth_unconfigured", "Edge read token signing key is not configured.");
        }

        if (string.IsNullOrEmpty(token) || token.Length > MaxTokenLength)
        {
            return new EdgeReadTokenInvalid("malformed_token", "Edge read token is missing or malformed.");
        }

        if (!TrySplitThreeSegments(token, out var version, out var encodedPayload, out var encodedSignature, out var secondDot))
        {
            return new EdgeReadTokenInvalid("malformed_token", "Edge read token is malformed.");
        }

        if (!version.SequenceEqual(Version))
        {
            return new EdgeReadTokenInvalid("unsupported_version", "Edge read token version is not supported.");
        }

        if (!Base64Url.IsValid(encodedPayload, out var payloadByteLength)
            || payloadByteLength <= 0
            || !Base64Url.IsValid(encodedSignature, out var signatureByteLength)
            || signatureByteLength != HMACSHA256.HashSizeInBytes)
        {
            return new EdgeReadTokenInvalid("malformed_token", "Edge read token encoding is invalid.");
        }

        Span<byte> signature = stackalloc byte[HMACSHA256.HashSizeInBytes];
        if (!Base64Url.TryDecodeFromChars(encodedSignature, signature, out var signatureWritten)
            || signatureWritten != HMACSHA256.HashSizeInBytes)
        {
            return new EdgeReadTokenInvalid("malformed_token", "Edge read token signature encoding is invalid.");
        }

        Span<byte> expectedMac = stackalloc byte[HMACSHA256.HashSizeInBytes];
        ComputeTokenMac(key, token.AsSpan(0, secondDot), expectedMac);
        if (!CryptographicOperations.FixedTimeEquals(expectedMac, signature))
        {
            return new EdgeReadTokenInvalid("invalid_signature", "Edge read token signature is invalid.");
        }

        if (!TryDeserializeClaims(encodedPayload, payloadByteLength, out var claims, out var payloadError))
        {
            return payloadError;
        }

        if (claims is null
            || string.IsNullOrEmpty(claims.ProjectId)
            || string.IsNullOrEmpty(claims.Scope)
            || string.IsNullOrEmpty(claims.CallerId))
        {
            return new EdgeReadTokenInvalid("invalid_claims", "Edge read token claims are incomplete.");
        }

        if (claims.ExpiresAt <= _timeProvider.GetUtcNow().ToUnixTimeSeconds())
        {
            return new EdgeReadTokenInvalid("token_expired", "Edge read token has expired.");
        }

        if (expectedProjectId is not null && !string.Equals(claims.ProjectId, expectedProjectId, StringComparison.Ordinal))
        {
            return new EdgeReadTokenInvalid("project_mismatch", "Edge read token does not match the requested project.");
        }

        if (requiredScope is not null && !string.Equals(claims.Scope, requiredScope, StringComparison.Ordinal))
        {
            return new EdgeReadTokenInvalid("insufficient_scope", "Edge read token lacks the required scope.");
        }

        return claims;
    }

    public EdgeAuthOutcome VerifyEdgeAuth(
        string? headerValue,
        string projectId,
        string path,
        int maxSkewSeconds = DefaultEdgeAuthMaxSkewSeconds)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxSkewSeconds);

        if (_signingKey is not { Length: > 0 } key)
        {
            return new EdgeAuthInvalid("edge_auth_unconfigured", "Edge read signing key is not configured.");
        }

        if (string.IsNullOrEmpty(headerValue) || headerValue.Length > MaxEdgeAuthLength)
        {
            return new EdgeAuthInvalid("malformed_edge_auth", "Edge auth header is missing or malformed.");
        }

        if (string.IsNullOrEmpty(projectId)
            || string.IsNullOrEmpty(path)
            || projectId.AsSpan().IndexOfAny(LineBreakChars) >= 0
            || path.AsSpan().IndexOfAny(LineBreakChars) >= 0)
        {
            return new EdgeAuthInvalid("invalid_edge_auth_target", "Project or path is invalid for edge auth verification.");
        }

        if (!TrySplitThreeSegments(headerValue, out var version, out var timestampText, out var encodedSignature, out _))
        {
            return new EdgeAuthInvalid("malformed_edge_auth", "Edge auth header is malformed.");
        }

        if (!version.SequenceEqual(Version))
        {
            return new EdgeAuthInvalid("unsupported_version", "Edge auth header version is not supported.");
        }

        if ((timestampText.Length > 1 && timestampText[0] == '0')
            || !long.TryParse(timestampText, NumberStyles.None, CultureInfo.InvariantCulture, out var timestamp))
        {
            return new EdgeAuthInvalid("malformed_edge_auth", "Edge auth timestamp is invalid.");
        }

        if (!Base64Url.IsValid(encodedSignature, out var signatureByteLength)
            || signatureByteLength != HMACSHA256.HashSizeInBytes)
        {
            return new EdgeAuthInvalid("malformed_edge_auth", "Edge auth signature encoding is invalid.");
        }

        Span<byte> signature = stackalloc byte[HMACSHA256.HashSizeInBytes];
        if (!Base64Url.TryDecodeFromChars(encodedSignature, signature, out var signatureWritten)
            || signatureWritten != HMACSHA256.HashSizeInBytes)
        {
            return new EdgeAuthInvalid("malformed_edge_auth", "Edge auth signature encoding is invalid.");
        }

        Span<byte> expectedMac = stackalloc byte[HMACSHA256.HashSizeInBytes];
        ComputeEdgeAuthMac(key, projectId, path, timestampText, expectedMac);
        if (!CryptographicOperations.FixedTimeEquals(expectedMac, signature))
        {
            return new EdgeAuthInvalid("invalid_signature", "Edge auth signature is invalid.");
        }

        var now = _timeProvider.GetUtcNow().ToUnixTimeSeconds();
        var skew = now >= timestamp ? (ulong)(now - timestamp) : (ulong)(timestamp - now);
        if (skew > (ulong)maxSkewSeconds)
        {
            return new EdgeAuthInvalid("edge_auth_expired", "Edge auth timestamp is outside the allowed skew window.");
        }

        return new EdgeAuthVerified(projectId, path, timestamp);
    }

    public static string SignEdgeAuth(string signingKey, string projectId, string path, long unixSeconds)
    {
        ArgumentException.ThrowIfNullOrEmpty(signingKey);
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentOutOfRangeException.ThrowIfNegative(unixSeconds);

        if (projectId.AsSpan().IndexOfAny(LineBreakChars) >= 0)
        {
            throw new ArgumentException("Project ID must not contain line breaks.", nameof(projectId));
        }

        if (path.AsSpan().IndexOfAny(LineBreakChars) >= 0)
        {
            throw new ArgumentException("Path must not contain line breaks.", nameof(path));
        }

        var timestampText = unixSeconds.ToString(CultureInfo.InvariantCulture);
        Span<byte> mac = stackalloc byte[HMACSHA256.HashSizeInBytes];
        ComputeEdgeAuthMac(Encoding.UTF8.GetBytes(signingKey), projectId, path, timestampText, mac);
        return $"{Version}.{timestampText}.{Base64Url.EncodeToString(mac)}";
    }

    private static bool TrySplitThreeSegments(
        string value,
        out ReadOnlySpan<char> first,
        out ReadOnlySpan<char> second,
        out ReadOnlySpan<char> third,
        out int secondDot)
    {
        var firstDot = value.IndexOf('.');
        if (firstDot <= 0)
        {
            first = default;
            second = default;
            third = default;
            secondDot = -1;
            return false;
        }

        secondDot = value.IndexOf('.', firstDot + 1);
        if (secondDot <= firstDot + 1
            || secondDot == value.Length - 1
            || value.IndexOf('.', secondDot + 1) >= 0)
        {
            first = default;
            second = default;
            third = default;
            secondDot = -1;
            return false;
        }

        first = value.AsSpan(0, firstDot);
        second = value.AsSpan(firstDot + 1, secondDot - firstDot - 1);
        third = value.AsSpan(secondDot + 1);
        return true;
    }

    private static bool TryDeserializeClaims(
        ReadOnlySpan<char> encodedPayload,
        int payloadByteLength,
        out EdgeReadTokenClaims? claims,
        out EdgeReadTokenInvalid error)
    {
        if (payloadByteLength <= StackBufferLimit)
        {
            Span<byte> stackBuffer = stackalloc byte[payloadByteLength];
            return TryDecodeAndDeserializeClaims(encodedPayload, stackBuffer, out claims, out error);
        }

        var rented = ArrayPool<byte>.Shared.Rent(payloadByteLength);
        try
        {
            return TryDecodeAndDeserializeClaims(encodedPayload, rented.AsSpan(0, payloadByteLength), out claims, out error);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static bool TryDecodeAndDeserializeClaims(
        ReadOnlySpan<char> encodedPayload,
        Span<byte> buffer,
        out EdgeReadTokenClaims? claims,
        out EdgeReadTokenInvalid error)
    {
        if (!Base64Url.TryDecodeFromChars(encodedPayload, buffer, out var payloadWritten))
        {
            claims = null;
            error = new EdgeReadTokenInvalid("malformed_token", "Edge read token payload encoding is invalid.");
            return false;
        }

        try
        {
            claims = JsonSerializer.Deserialize<EdgeReadTokenClaims>(buffer[..payloadWritten], ServerJson.Options);
            error = default;
            return true;
        }
        catch (JsonException)
        {
            claims = null;
            error = new EdgeReadTokenInvalid("malformed_token", "Edge read token payload is not valid JSON.");
            return false;
        }
    }

    private static void ComputeTokenMac(ReadOnlySpan<byte> key, ReadOnlySpan<char> signingInput, Span<byte> destination)
    {
        var maxBytes = Encoding.UTF8.GetMaxByteCount(signingInput.Length);
        if (maxBytes <= StackBufferLimit)
        {
            Span<byte> buffer = stackalloc byte[maxBytes];
            var written = Encoding.UTF8.GetBytes(signingInput, buffer);
            HMACSHA256.HashData(key, buffer[..written], destination);
            return;
        }

        var rented = ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
            var written = Encoding.UTF8.GetBytes(signingInput, rented);
            HMACSHA256.HashData(key, rented.AsSpan(0, written), destination);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static void ComputeEdgeAuthMac(
        ReadOnlySpan<byte> key,
        string projectId,
        string path,
        ReadOnlySpan<char> timestampText,
        Span<byte> destination)
    {
        var maxBytes = EdgeAuthDomainPrefixUtf8.Length
            + 3
            + Encoding.UTF8.GetMaxByteCount(projectId.Length)
            + Encoding.UTF8.GetMaxByteCount(path.Length)
            + Encoding.UTF8.GetMaxByteCount(timestampText.Length);
        if (maxBytes <= StackBufferLimit)
        {
            Span<byte> buffer = stackalloc byte[maxBytes];
            var written = WriteEdgeAuthPayload(buffer, projectId, path, timestampText);
            HMACSHA256.HashData(key, buffer[..written], destination);
            return;
        }

        var rented = ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
            var written = WriteEdgeAuthPayload(rented, projectId, path, timestampText);
            HMACSHA256.HashData(key, rented.AsSpan(0, written), destination);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static int WriteEdgeAuthPayload(
        Span<byte> buffer,
        string projectId,
        string path,
        ReadOnlySpan<char> timestampText)
    {
        var pos = 0;
        EdgeAuthDomainPrefixUtf8.CopyTo(buffer);
        pos += EdgeAuthDomainPrefixUtf8.Length;
        buffer[pos++] = (byte)'\n';
        pos += Encoding.UTF8.GetBytes(projectId, buffer[pos..]);
        buffer[pos++] = (byte)'\n';
        pos += Encoding.UTF8.GetBytes(path, buffer[pos..]);
        buffer[pos++] = (byte)'\n';
        pos += Encoding.UTF8.GetBytes(timestampText, buffer[pos..]);
        return pos;
    }
}
