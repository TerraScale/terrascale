using TerraScale.Server.Infrastructure;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TerraScale.Server.Features.Hosting.GitHub;

internal sealed record GitHubClaims(string Repository, string RepositoryId, string OwnerId, string Event, string Ref, string? Environment, string Jti, long Exp);
internal sealed record Refused(string Reason, string? Repository = null);
internal readonly union Verification(GitHubClaims, Refused);

internal sealed class GitHubVerifier(IHttpClientFactory clients, TimeProvider clock, ServerConfig config) : IDisposable
{
    private const string Issuer = "https://token.actions.githubusercontent.com";
    private const int ClockSkewSeconds = 60;
    private readonly SemaphoreSlim gate = new(1);
    private Dictionary<string, RSAParameters> keys = new(StringComparer.Ordinal);
    private DateTimeOffset fetched;
    private DateTimeOffset attempted;

    public void Dispose() => gate.Dispose();

    internal async ValueTask<Verification> VerifyAsync(string? token, CancellationToken ct)
    {
        if (token is not { Length: > 0 and <= 16384 } || token.Split('.') is not [var header, var payload, var signature]
            || !Canonical(header) || !Canonical(payload))
        {
            return new Refused("malformed");
        }
        try
        {
            var h = JsonSerializer.Deserialize<JsonElement>(Base64Url.DecodeFromChars(header), ServerJson.Options);
            var p = JsonSerializer.Deserialize<JsonElement>(Base64Url.DecodeFromChars(payload), ServerJson.Options);
            if (h.ValueKind != JsonValueKind.Object || p.ValueKind != JsonValueKind.Object) { return new Refused("malformed"); }
            var repo = Text(p, "repository");
            if (Text(h, "alg") != "RS256" || h.TryGetProperty("crit", out _)) { return new Refused("algorithm"); }
            if (!Canonical(signature)) { return new Refused("signature"); }
            if (Text(h, "kid") is not { Length: > 0 and <= 256 } kid || await KeyAsync(kid, ct) is not { } key)
            {
                return new Refused("signing_key_unavailable");
            }
            using var rsa = RSA.Create(key);
            if (!rsa.VerifyData(Encoding.ASCII.GetBytes(header + "." + payload), Base64Url.DecodeFromChars(signature), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            {
                return new Refused("signature");
            }
            if (Text(p, "iss") != Issuer) { return new Refused("issuer", repo); }
            var audience = config.LocalServer is null ? "https://api.terrascale.tech" : config.PublicUrl;
            if (Text(p, "aud") != audience) { return new Refused("audience", repo); }
            var now = clock.GetUtcNow().ToUnixTimeSeconds();
            if (Number(p, "exp") is not long exp || exp <= now || exp > now + 3600 + ClockSkewSeconds) { return new Refused("expiry", repo); }
            if (Number(p, "iat") is not long issued || issued > now + ClockSkewSeconds || issued < now - 3600) { return new Refused("issued_at", repo); }
            if (Number(p, "nbf") is not long start || start > now + ClockSkewSeconds || start <= 0) { return new Refused("not_before", repo); }
            if (repo is not { Length: > 0 and <= 141 } || Text(p, "jti") is not { Length: > 0 and <= 256 } jti
                || Text(p, "repository_id") is not { } id || !Numeric(id)
                || Text(p, "repository_owner_id") is not { } owner || !Numeric(owner))
            {
                return new Refused("identity", repo);
            }
            return new GitHubClaims(repo, id, owner, Text(p, "event_name") ?? "", Text(p, "ref") ?? "", Text(p, "environment"), jti, exp);
        }
        catch (Exception e) when (e is JsonException or CryptographicException or FormatException)
        {
            return new Refused("malformed");
        }
    }

    private static bool Numeric(string value) => value.Length is > 0 and <= 20 && value[0] != '0' && value.All(char.IsAsciiDigit);
    private static bool Canonical(string value) => value.Length > 0 && Base64Url.IsValid(value) && Base64Url.EncodeToString(Base64Url.DecodeFromChars(value)) == value;
    private static string? Text(JsonElement obj, string name) => obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static long? Number(JsonElement obj, string name) => obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;

    private async ValueTask<RSAParameters?> KeyAsync(string kid, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            var now = clock.GetUtcNow();
            if ((now - fetched >= TimeSpan.FromHours(1) || !keys.ContainsKey(kid)) && now - attempted >= TimeSpan.FromMinutes(1))
            {
                attempted = now;
                if (await FetchAsync() is { Count: > 0 } next)
                {
                    keys = next;
                    fetched = clock.GetUtcNow();
                }
            }
            return clock.GetUtcNow() - fetched < TimeSpan.FromHours(6) && keys.TryGetValue(kid, out var key) ? key : null;
        }
        finally { gate.Release(); }
    }

    private async Task<Dictionary<string, RSAParameters>?> FetchAsync()
    {
        using var client = clients.CreateClient(nameof(GitHubVerifier));
        try
        {
            using var response = await client.GetAsync(new Uri(Issuer + "/.well-known/jwks"), CancellationToken.None);
            if (!response.IsSuccessStatusCode) { return null; }
            var set = await response.Content.ReadFromJsonAsync<JsonElement>(ServerJson.Options, CancellationToken.None);
            if (set.ValueKind != JsonValueKind.Object || !set.TryGetProperty("keys", out var list) || list.ValueKind != JsonValueKind.Array) { return null; }
            var result = new Dictionary<string, RSAParameters>(StringComparer.Ordinal);
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || Text(item, "kty") != "RSA" || Text(item, "use") is not (null or "sig")
                    || Text(item, "alg") is not (null or "RS256") || Text(item, "kid") is not { Length: > 0 } kid
                    || Text(item, "n") is not { Length: <= 1400 } n || Text(item, "e") is not { Length: <= 11 } e
                    || !Canonical(n) || !Canonical(e)) { continue; }
                var modulus = Base64Url.DecodeFromChars(n);
                if (modulus.Length >= 256) { result[kid] = new RSAParameters { Modulus = modulus, Exponent = Base64Url.DecodeFromChars(e) }; }
            }
            return result;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException)
        {
            return null;
        }
    }
}
