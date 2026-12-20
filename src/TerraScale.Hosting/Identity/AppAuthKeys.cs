using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TerraScale.Hosting;

public sealed record AppAuthSecret(byte[] Key)
{
    public override string ToString() => nameof(AppAuthSecret);
}

public sealed record AppAuthJwk(string Kty, string Crv, string X, string Y, string Kid, string Use, string Alg);

public sealed class AppAuthKeys(AppAuthSecret secret) : IDisposable
{
    public const string Algorithm = "ES256";
    public const int Generation = 1;
    private const int MaxCached = 1024;
    private const int MaxTokenLength = 4096;
    private static readonly BigInteger Order = BigInteger.Parse(
        "0FFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551", NumberStyles.HexNumber, CultureInfo.InvariantCulture);

    private sealed record Material(ECDsa Key, AppAuthJwk Jwk);

    private readonly ConcurrentDictionary<string, Material> _keys = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    public AppAuthJwk PublicKey(AppKey key) => Load(key).Jwk;

    public string Sign(AppKey key, string type, IReadOnlyDictionary<string, object> claims)
    {
        ArgumentNullException.ThrowIfNull(claims);
        var material = Load(key);
        var header = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["alg"] = Algorithm,
            ["typ"] = type,
            ["kid"] = material.Jwk.Kid,
        }, HostingJson.Options);
        var payload = JsonSerializer.SerializeToUtf8Bytes(claims, HostingJson.Options);
        var input = Base64Url.EncodeToString(header) + "." + Base64Url.EncodeToString(payload);
        var signature = material.Key.SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return input + "." + Base64Url.EncodeToString(signature);
    }

    public JsonElement? Verify(AppKey key, string type, string? token)
    {
        if (token is not { Length: > 0 and <= MaxTokenLength } || token.Split('.') is not [var head, var body, var mac])
        {
            return null;
        }

        var material = Load(key);
        try
        {
            using var header = JsonDocument.Parse(Base64Url.DecodeFromChars(head));
            var root = header.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !Is(root, "alg", Algorithm) || !Is(root, "typ", type) || !Is(root, "kid", material.Jwk.Kid))
            {
                return null;
            }

            var signature = Base64Url.DecodeFromChars(mac);
            if (signature.Length != 64 || !material.Key.VerifyData(
                Encoding.ASCII.GetBytes(head + "." + body), signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            {
                return null;
            }

            using var claims = JsonDocument.Parse(Base64Url.DecodeFromChars(body));
            return claims.RootElement.ValueKind == JsonValueKind.Object ? claims.RootElement.Clone() : null;
        }
        catch (Exception exception) when (exception is FormatException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    public byte[] Mac(AppKey key, string purpose, string value)
    {
        ArgumentNullException.ThrowIfNull(key);
        var derived = HMACSHA256.HashData(secret.Key, Encoding.UTF8.GetBytes($"app-auth-mac:v1:{purpose}:{key.Id}"));
        return HMACSHA256.HashData(derived, Encoding.UTF8.GetBytes(value));
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var material in _keys.Values)
            {
                material.Key.Dispose();
            }

            _keys.Clear();
        }
    }

    private static bool Is(JsonElement root, string name, string expected) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.ValueEquals(expected);

    private Material Load(AppKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (_keys.TryGetValue(key.Id, out var cached))
        {
            return cached;
        }

        lock (_gate)
        {
            if (_keys.TryGetValue(key.Id, out cached))
            {
                return cached;
            }

            if (_keys.Count >= MaxCached)
            {
                foreach (var material in _keys.Values)
                {
                    material.Key.Dispose();
                }

                _keys.Clear();
            }

            var created = Create(key);
            _keys[key.Id] = created;
            return created;
        }
    }

    private Material Create(AppKey key)
    {
        for (var counter = 0; ; counter++)
        {
            var scalar = HMACSHA256.HashData(secret.Key, Encoding.UTF8.GetBytes($"app-auth-signing:v1:{key.Id}:{Generation}:{counter}"));
            var value = new BigInteger(scalar, isUnsigned: true, isBigEndian: true);
            if (value.IsZero || value >= Order)
            {
                continue;
            }

            var ecdsa = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, D = scalar });
            var point = ecdsa.ExportParameters(false).Q;
            var x = Base64Url.EncodeToString(point.X);
            var y = Base64Url.EncodeToString(point.Y);
            var thumbprint = SHA256.HashData(Encoding.UTF8.GetBytes($$"""{"crv":"P-256","kty":"EC","x":"{{x}}","y":"{{y}}"}"""));
            var kid = Base64Url.EncodeToString(thumbprint.AsSpan(0, 16));
            return new Material(ecdsa, new AppAuthJwk("EC", "P-256", x, y, kid, "sig", Algorithm));
        }
    }
}
