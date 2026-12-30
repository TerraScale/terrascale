using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.UserPools;

internal sealed record PoolSigningKey(string Id, string PrivateKey, long CreatedAt, long? RetiredAt = null)
{
    public override string ToString() => nameof(PoolSigningKey);
}

internal sealed record PoolSecrets(IReadOnlyList<PoolSigningKey> Keys, string RefreshKey, IReadOnlyDictionary<string, PoolProviderInput> Providers)
{
    public override string ToString() => nameof(PoolSecrets);
}

internal readonly record struct PoolAccessClaims(string UserId, string SessionId);

internal readonly record struct PoolRefreshToken(string SessionId, long Generation, string Proof);

internal static class PoolTokens
{
    internal const string RefreshPrefix = "tsur_";
    private const string TokenType = "at+jwt";

    private static readonly TimeSpan PublishedBefore = TimeSpan.FromSeconds(15);

    internal static PoolSigningKey NewKey(DateTimeOffset now)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return new PoolSigningKey(
            Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(12)), Convert.ToBase64String(key.ExportPkcs8PrivateKey()), now.ToUnixTimeMilliseconds());
    }

    internal static PoolSigningKey Signer(PoolSecrets secrets, DateTimeOffset now) =>
        secrets.Keys.FirstOrDefault(key => key.CreatedAt <= (now - PublishedBefore).ToUnixTimeMilliseconds()) ?? secrets.Keys[^1];

    internal static string Sign(PoolSigningKey signing, IReadOnlyDictionary<string, object?> claims)
    {
        var header = JsonSerializer.SerializeToUtf8Bytes(
            new Dictionary<string, string>(StringComparer.Ordinal) { ["alg"] = "ES256", ["kid"] = signing.Id, ["typ"] = TokenType }, ServerJson.Options);
        var body = JsonSerializer.SerializeToUtf8Bytes(claims, ServerJson.Options);
        var input = $"{Base64Url.EncodeToString(header)}.{Base64Url.EncodeToString(body)}";
        using var key = Open(signing);
        return $"{input}.{Base64Url.EncodeToString(key.SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256))}";
    }

    internal static PoolAccessClaims? Read(PoolSecrets secrets, string token, string issuer, DateTimeOffset now)
    {
        if (token is not { Length: > 0 and <= 4096 } || token.Split('.') is not [var head, var body, var signature])
        {
            return null;
        }

        try
        {
            using var header = JsonDocument.Parse(Base64Url.DecodeFromChars(head));
            if (Text(header.RootElement, "alg") != "ES256" || Text(header.RootElement, "typ") != TokenType
                || Text(header.RootElement, "kid") is not { } id || secrets.Keys.FirstOrDefault(candidate => candidate.Id == id) is not { } signing)
            {
                return null;
            }

            using var key = Open(signing);
            if (!key.VerifyData(Encoding.ASCII.GetBytes($"{head}.{body}"), Base64Url.DecodeFromChars(signature), HashAlgorithmName.SHA256))
            {
                return null;
            }

            using var claims = JsonDocument.Parse(Base64Url.DecodeFromChars(body));
            var root = claims.RootElement;
            return Text(root, "iss") == issuer
                && root.TryGetProperty("exp", out var expires) && expires.TryGetInt64(out var until) && until > now.ToUnixTimeSeconds()
                && Text(root, "sub") is { } user && Text(root, "sid") is { } session
                    ? new PoolAccessClaims(user, session)
                    : null;
        }
        catch (Exception exception) when (exception is FormatException or JsonException or InvalidOperationException or CryptographicException)
        {
            return null;
        }
    }

    internal static IReadOnlyDictionary<string, string> PublicKey(PoolSigningKey signing)
    {
        using var key = Open(signing);
        var point = key.ExportParameters(includePrivateParameters: false).Q;
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["kty"] = "EC",
            ["crv"] = "P-256",
            ["use"] = "sig",
            ["alg"] = "ES256",
            ["kid"] = signing.Id,
            ["x"] = Base64Url.EncodeToString(point.X),
            ["y"] = Base64Url.EncodeToString(point.Y),
        };
    }

    internal static string Refresh(PoolSecrets secrets, string session, long generation, string nonce) =>
        $"{RefreshPrefix}{session}.{generation.ToString(CultureInfo.InvariantCulture)}.{Proof(secrets, session, generation, nonce)}";

    internal static PoolRefreshToken? ReadRefresh(string? token) =>
        token is { Length: <= 200 } && token.StartsWith(RefreshPrefix, StringComparison.Ordinal)
        && token[RefreshPrefix.Length..].Split('.') is [{ Length: 32 } session, var generation, { Length: 43 } proof]
        && session.All(char.IsAsciiHexDigitLower)
        && long.TryParse(generation, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? new PoolRefreshToken(session, number, proof)
            : null;

    internal static bool Proves(PoolSecrets secrets, PoolRefreshToken token, string nonce) =>
        CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(Proof(secrets, token.SessionId, token.Generation, nonce)), Encoding.ASCII.GetBytes(token.Proof));

    private static string Proof(PoolSecrets secrets, string session, long generation, string nonce) =>
        Base64Url.EncodeToString(HMACSHA256.HashData(
            Convert.FromBase64String(secrets.RefreshKey),
            Encoding.ASCII.GetBytes($"{session}.{generation.ToString(CultureInfo.InvariantCulture)}.{nonce}")));

    private static ECDsa Open(PoolSigningKey signing)
    {
        var key = ECDsa.Create();
        key.ImportPkcs8PrivateKey(Convert.FromBase64String(signing.PrivateKey), out _);
        return key;
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
