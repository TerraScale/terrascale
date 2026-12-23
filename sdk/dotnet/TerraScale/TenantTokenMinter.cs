using System.Buffers;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TerraScale;

public readonly record struct TenantTokenMinterUnavailable(string Reason);

public readonly union CreateTenantTokenMinterOutcome(TenantTokenMinter, TenantTokenMinterUnavailable, ApiFailure);

public sealed class TenantTokenMinter
{
    public const string Prefix = "ts_tt_";

    public static readonly TimeSpan MaxLifetime = TimeSpan.FromHours(1);

    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromMinutes(15);

    private static readonly string[] TokenScopes = ["db:read", "db:write", "db:admin", "live:subscribe"];

    private readonly byte[] _signingKey;
    private readonly TimeProvider _timeProvider;

    public TenantTokenMinter(string apiKeySecret, string keyId, string projectId, IReadOnlyList<string>? defaultScopes = null, TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(apiKeySecret);
        ArgumentException.ThrowIfNullOrEmpty(keyId);
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        _signingKey = HMACSHA256.HashData(Encoding.UTF8.GetBytes(apiKeySecret), "terrascale:tenant-token:v1"u8);
        KeyId = keyId;
        ProjectId = projectId;
        DefaultScopes = defaultScopes is { Count: > 0 }
            ? [.. defaultScopes.Where(static s => TokenScopes.Contains(s, StringComparer.Ordinal))]
            : ["db:read", "db:write"];
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public string KeyId { get; }

    public string ProjectId { get; }

    public IReadOnlyList<string> DefaultScopes { get; }

    public static async Task<CreateTenantTokenMinterOutcome> CreateAsync(TerraScaleClient keyClient, string apiKeySecret, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keyClient);
        ArgumentException.ThrowIfNullOrEmpty(apiKeySecret);
        return await keyClient.Projects.GetCurrentKeyAsync(cancellationToken) switch
        {
            CurrentKeyInfo { TenantTokens: true } key => new TenantTokenMinter(apiKeySecret, key.KeyId, key.ProjectId, key.Scopes),
            CurrentKeyInfo => new TenantTokenMinterUnavailable("This key was created before tenant tokens existed. Rotate it or create a new key."),
            ApiFailure failure => failure,
        };
    }

    public string Mint(string tenantId, IReadOnlyList<string>? scopes = null, TimeSpan? lifetime = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(tenantId);
        var span = lifetime ?? DefaultLifetime;
        if (span <= TimeSpan.Zero || span > MaxLifetime)
        {
            throw new ArgumentOutOfRangeException(nameof(lifetime), "Tenant tokens live between one second and one hour.");
        }

        if (tenantId.Length != 32 || !tenantId.All(static c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f'))
        {
            throw new ArgumentException("tenantId must be a 32-character tenant id.", nameof(tenantId));
        }

        string[] chosen = [.. (scopes is { Count: > 0 } ? scopes : DefaultScopes).Distinct(StringComparer.Ordinal)];
        if (chosen.Length == 0 || chosen.Any(static s => !TokenScopes.Contains(s, StringComparer.Ordinal)))
        {
            throw new ArgumentException("Tenant tokens carry only db:read, db:write, db:admin and live:subscribe.", nameof(scopes));
        }

        var now = _timeProvider.GetUtcNow().ToUnixTimeSeconds();
        var payload = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(payload))
        {
            writer.WriteStartObject();
            writer.WriteNumber("v", 1);
            writer.WriteString("k", KeyId);
            writer.WriteString("p", ProjectId);
            writer.WriteString("t", tenantId);
            writer.WriteString("s", string.Join(',', chosen));
            writer.WriteNumber("iat", now);
            writer.WriteNumber("exp", now + (long)Math.Ceiling(span.TotalSeconds));
            writer.WriteEndObject();
        }

        var signed = Prefix + Base64Url.EncodeToString(payload.WrittenSpan);
        var signature = HMACSHA256.HashData(_signingKey, Encoding.ASCII.GetBytes(signed));
        return signed + "." + Base64Url.EncodeToString(signature);
    }
}
