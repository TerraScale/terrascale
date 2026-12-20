using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Engine;

namespace TerraScale.Hosting;

public sealed record AppAuthSecret(byte[] Key)
{
    public override string ToString() => nameof(AppAuthSecret);
}

public sealed record AppAuthJwk(string Kty, string Crv, string X, string Y, string Kid, string Use, string Alg);

public sealed partial class AppAuthKeys(AppAuthSecret secret, DocumentEngine engine, HostingDatabase database, TimeProvider time) : IDisposable
{
    public const string Algorithm = "ES256";
    private const int MaxCached = 4096;
    private const int MaxTokenLength = 4096;
    private static readonly BigInteger Order = BigInteger.Parse(
        "0FFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551", NumberStyles.HexNumber, CultureInfo.InvariantCulture);

    private sealed record Material(ECDsa Key, AppAuthJwk Jwk);

    private readonly ConcurrentDictionary<string, Material> _keys = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    public IReadOnlyList<AppAuthJwk> Published(AppKeyRing ring) => [.. Generations(ring).Select(generation => Load(ring.Key, generation).Jwk)];

    public string Sign(AppKeyRing ring, string type, IReadOnlyDictionary<string, object> claims)
    {
        ArgumentNullException.ThrowIfNull(ring);
        ArgumentNullException.ThrowIfNull(claims);
        var material = Load(ring.Key, ring.Generation);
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

    public JsonElement? Verify(AppKeyRing ring, string type, string? token)
    {
        ArgumentNullException.ThrowIfNull(ring);
        if (token is not { Length: > 0 and <= MaxTokenLength } || token.Split('.') is not [var head, var body, var mac])
        {
            return null;
        }

        try
        {
            using var header = JsonDocument.Parse(Base64Url.DecodeFromChars(head));
            var root = header.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !Is(root, "alg", Algorithm) || !Is(root, "typ", type)
                || !root.TryGetProperty("kid", out var kid) || kid.ValueKind != JsonValueKind.String
                || Generations(ring).Select(generation => Load(ring.Key, generation)).FirstOrDefault(item => kid.ValueEquals(item.Jwk.Kid)) is not { } material)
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

    private Material Load(AppKey key, int generation)
    {
        ArgumentNullException.ThrowIfNull(key);
        var id = $"{key.Id}:{generation}";
        if (_keys.TryGetValue(id, out var cached))
        {
            return cached;
        }

        lock (_gate)
        {
            if (_keys.TryGetValue(id, out cached))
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

            var created = Create(key, generation);
            _keys[id] = created;
            return created;
        }
    }

    private Material Create(AppKey key, int generation)
    {
        for (var counter = 0; ; counter++)
        {
            var scalar = HMACSHA256.HashData(secret.Key, Encoding.UTF8.GetBytes($"app-auth-signing:v1:{key.Id}:{generation}:{counter}"));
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
