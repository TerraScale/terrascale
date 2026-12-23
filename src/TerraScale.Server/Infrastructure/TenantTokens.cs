using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TerraScale.Server.Infrastructure;

public readonly record struct TenantTokenClaims(
    string KeyId,
    string ProjectId,
    string TenantId,
    ApiKeyScopes Scopes,
    long IssuedAt,
    long ExpiresAt,
    string SignedPart,
    byte[] Signature);

public readonly record struct TenantTokenMalformed(string Reason);

public readonly union TenantTokenParseOutcome(TenantTokenClaims, TenantTokenMalformed);

public readonly record struct IssuedTenantToken(string Token, DateTimeOffset ExpiresAt, IReadOnlyList<string> Scopes);

public readonly record struct TenantTokenRefused(int StatusCode, string Code, string Message);

public readonly union TenantTokenIssueOutcome(IssuedTenantToken, TenantTokenRefused);

public static class TenantTokens
{
    public const string Prefix = "ts_tt_";
    public const int Version = 1;
    public const int MaxLifetimeSeconds = 3600;
    public const int DefaultLifetimeSeconds = 900;
    public const int MinLifetimeSeconds = 30;
    public const int MaxClockSkewSeconds = 60;
    public const int MaxTokenLength = 2048;
    public const ApiKeyScopes AllowedScopes = ApiKeyScopes.DbRead | ApiKeyScopes.DbWrite | ApiKeyScopes.DbAdmin | ApiKeyScopes.LiveRead;

    private static ReadOnlySpan<byte> DerivationLabel => "terrascale:tenant-token:v1"u8;

    public static bool IsTenantToken(ReadOnlySpan<char> token) => token.StartsWith(Prefix, StringComparison.Ordinal);

    public static string DeriveSigningKeyText(string secret)
    {
        ArgumentException.ThrowIfNullOrEmpty(secret);
        var key = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), DerivationLabel);
        return Base64Url.EncodeToString(key);
    }

    public static bool TryReadSigningKey(string text, out byte[] key)
    {
        key = [];
        if (!CryptoService.TryBase64UrlDecode(text, out var decoded) || decoded.Length != 32)
        {
            return false;
        }

        key = decoded;
        return true;
    }

    public static string Mint(byte[] signingKey, string keyId, string projectId, string tenantId, ApiKeyScopes scopes, long issuedAt, long expiresAt)
    {
        ArgumentNullException.ThrowIfNull(signingKey);
        var payload = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["v"] = Version,
            ["k"] = keyId,
            ["p"] = projectId,
            ["t"] = tenantId,
            ["s"] = ApiKeyScopePolicy.ToStored(scopes),
            ["iat"] = issuedAt,
            ["exp"] = expiresAt,
        }, ServerJson.Options);
        var signed = Prefix + Base64Url.EncodeToString(payload);
        var signature = HMACSHA256.HashData(signingKey, Encoding.ASCII.GetBytes(signed));
        return signed + "." + Base64Url.EncodeToString(signature);
    }

    public static bool SignatureMatches(byte[] signingKey, TenantTokenClaims claims)
    {
        ArgumentNullException.ThrowIfNull(signingKey);
        Span<byte> expected = stackalloc byte[32];
        Span<byte> data = stackalloc byte[claims.SignedPart.Length];
        Encoding.ASCII.GetBytes(claims.SignedPart, data);
        HMACSHA256.HashData(signingKey, data, expected);
        return CryptographicOperations.FixedTimeEquals(expected, claims.Signature);
    }

    public static TenantTokenParseOutcome Parse(ReadOnlySpan<char> token)
    {
        if (token.Length is <= 6 or > MaxTokenLength || !IsTenantToken(token))
        {
            return new TenantTokenMalformed("Tenant token is malformed.");
        }

        var dot = token.LastIndexOf('.');
        if (dot <= Prefix.Length || dot == token.Length - 1)
        {
            return new TenantTokenMalformed("Tenant token is malformed.");
        }

        var signedPart = token[..dot];
        if (!TryDecode(token[Prefix.Length..dot], out var payload)
            || !TryDecode(token[(dot + 1)..], out var signature)
            || signature.Length != 32)
        {
            return new TenantTokenMalformed("Tenant token is malformed.");
        }

        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !TryInt(root, "v", out var version) || version != Version
                || !TryText(root, "k", out var keyId)
                || !TryText(root, "p", out var projectId)
                || !TryText(root, "t", out var tenantId)
                || !TryText(root, "s", out var scopeText)
                || !TryInt(root, "iat", out var issuedAt)
                || !TryInt(root, "exp", out var expiresAt))
            {
                return new TenantTokenMalformed("Tenant token is malformed.");
            }

            var scopes = ApiKeyScopePolicy.FromStored(scopeText);
            return scopes == ApiKeyScopes.None || !ApiKeyTenantAccess.IsTenantId(tenantId)
                ? new TenantTokenMalformed("Tenant token is malformed.")
                : new TenantTokenClaims(keyId, projectId, tenantId, scopes, issuedAt, expiresAt, signedPart.ToString(), signature);
        }
        catch (JsonException)
        {
            return new TenantTokenMalformed("Tenant token is malformed.");
        }
    }

    public static string? LifetimeProblem(long issuedAt, long expiresAt, long now) =>
        expiresAt <= now ? "Tenant token expired."
        : expiresAt - issuedAt > MaxLifetimeSeconds ? $"Tenant tokens may live at most {MaxLifetimeSeconds} seconds."
        : issuedAt > now + MaxClockSkewSeconds ? "Tenant token was issued in the future; check the clock of the server that minted it."
        : null;

    private static bool TryDecode(ReadOnlySpan<char> text, out byte[] bytes)
    {
        bytes = [];
        if (text.IsEmpty)
        {
            return false;
        }

        var buffer = new byte[Base64Url.GetMaxDecodedLength(text.Length)];
        if (Base64Url.DecodeFromChars(text, buffer, out var consumed, out var written) != System.Buffers.OperationStatus.Done || consumed != text.Length)
        {
            return false;
        }

        bytes = buffer[..written];
        return true;
    }

    private static bool TryText(JsonElement root, string name, out string value)
    {
        value = string.Empty;
        if (!root.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.String || element.GetString() is not { Length: > 0 and <= 256 } text)
        {
            return false;
        }

        value = text;
        return true;
    }

    private static bool TryInt(JsonElement root, string name, out long value)
    {
        value = 0;
        return root.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out value);
    }
}
