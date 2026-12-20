using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Hosting;

public sealed record AppKeyRing(AppKey Key, int Generation, long RotatedAt, long OverlapUntil, long Now);

public sealed record RotateAppAuthKeyRequest(bool RetirePrevious = false);

public readonly union AppKeyRingResult(AppKeyRing, HostingError);

public sealed record AppAuthSigningKey(string Kid, string Status, DateTimeOffset? RetiresAt);

public sealed record AppAuthSigningKeys(IReadOnlyList<AppAuthSigningKey> Items, DateTimeOffset? RotatedAt, DateTimeOffset RotatableAt);

public readonly union AppAuthSigningKeysResult(AppAuthSigningKeys, HostingError);

public sealed partial class AppAuthKeys
{
    public const string CurrentKey = "current";
    public const string NextKey = "next";
    public const string PreviousKey = "previous";
    public const int OverlapSeconds = 86400;
    public const int MinRotationSeconds = 600;
    private const int MaxGeneration = 1_000_000;
    private static readonly TimeSpan RingLifetime = TimeSpan.FromSeconds(15);

    private sealed record CachedRing(int Generation, long RotatedAt, long OverlapUntil, DateTimeOffset LoadedAt);
    private sealed record StoredRing(int Generation, long RotatedAt, long OverlapUntil, string? Version);
    private readonly union StoredRingResult(StoredRing, HostingError);

    private readonly ConcurrentDictionary<string, CachedRing> _rings = new(StringComparer.Ordinal);

    public async ValueTask<AppKeyRingResult> RingAsync(AppKey key, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        var now = time.GetUtcNow();
        if (_rings.TryGetValue(key.Id, out var cached) && now - cached.LoadedAt < RingLifetime)
        {
            return new AppKeyRing(key, cached.Generation, cached.RotatedAt, cached.OverlapUntil, now.ToUnixTimeSeconds());
        }

        return await LoadRingAsync(key, ct) switch
        {
            StoredRing stored => Remember(key, stored, now),
            HostingError error => error,
        };
    }

    public async ValueTask<AppAuthSigningKeysResult> ListAsync(AppKey key, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        var now = time.GetUtcNow();
        return await LoadRingAsync(key, ct) switch
        {
            StoredRing stored => Describe(Remember(key, stored, now)),
            HostingError error => error,
        };
    }

    public async ValueTask<AppAuthSigningKeysResult> RotateAsync(AppKey key, RotateAppAuthKeyRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(request);
        var loaded = await LoadRingAsync(key, ct);
        if (loaded is not StoredRing stored)
        {
            return loaded switch
            {
                HostingError error => error,
                StoredRing => HostingError.Storage(),
            };
        }

        var now = time.GetUtcNow();
        var seconds = now.ToUnixTimeSeconds();
        if (!request.RetirePrevious && stored.RotatedAt > 0 && seconds - stored.RotatedAt < MinRotationSeconds)
        {
            return new HostingError(409, "auth_key_rotation_too_soon",
                $"Signing keys rotate at most once every {MinRotationSeconds / 60} minutes so relying parties can fetch the next key first.");
        }

        if (stored.Generation >= MaxGeneration)
        {
            return HostingError.Conflict();
        }

        var generation = stored.Generation + 1;
        var overlap = request.RetirePrevious ? seconds : seconds + OverlapSeconds;
        var fields = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["generation"] = generation,
            ["rotated_at"] = seconds,
            ["overlap_until"] = overlap,
        };
        if (stored.Version is null)
        {
            fields["project_id"] = key.ProjectId;
            fields["app_id"] = key.Id;
        }

        var payload = JsonSerializer.SerializeToElement(fields, HostingJson.Options);
        var saved = stored.Version is { } version
            ? await engine.UpdateDocumentConditionalAsync(database.DatabaseKey, HostingSchema.AuthKeys, key.Id, payload, partial: true, version, ct) switch
            {
                StoredDocument => null,
                PreconditionFailed or DocumentNotFound or UniqueConstraintFailure => HostingError.Conflict(),
                ForeignKeyFailure => HostingError.Missing(),
                CollectionNotFound or EngineValidationFailure or StorageFailure => HostingError.Storage(),
            }
            : await engine.InsertDocumentAsync(database.DatabaseKey, HostingSchema.AuthKeys, payload, key.Id, ct) switch
            {
                StoredDocument => null,
                UniqueConstraintFailure or DocumentNotFound => HostingError.Conflict(),
                ForeignKeyFailure => HostingError.Missing(),
                CollectionNotFound or EngineValidationFailure or StorageFailure => HostingError.Storage(),
            };
        return saved is { } failure ? failure : Describe(Remember(key, new StoredRing(generation, seconds, overlap, null), now));
    }

    private static IEnumerable<int> Generations(AppKeyRing ring)
    {
        yield return ring.Generation;
        yield return ring.Generation + 1;
        if (Retiring(ring))
        {
            yield return ring.Generation - 1;
        }
    }

    private static bool Retiring(AppKeyRing ring) => ring.Generation > 1 && ring.Now < ring.OverlapUntil;

    private AppKeyRing Remember(AppKey key, StoredRing stored, DateTimeOffset now)
    {
        _rings[key.Id] = new CachedRing(stored.Generation, stored.RotatedAt, stored.OverlapUntil, now);
        if (_rings.Count > MaxCached)
        {
            _rings.Clear();
        }

        return new AppKeyRing(key, stored.Generation, stored.RotatedAt, stored.OverlapUntil, now.ToUnixTimeSeconds());
    }

    private AppAuthSigningKeys Describe(AppKeyRing ring)
    {
        var rotated = ring.RotatedAt > 0 ? DateTimeOffset.FromUnixTimeSeconds(ring.RotatedAt) : (DateTimeOffset?)null;
        var items = new List<AppAuthSigningKey>
        {
            new(Load(ring.Key, ring.Generation).Jwk.Kid, CurrentKey, null),
            new(Load(ring.Key, ring.Generation + 1).Jwk.Kid, NextKey, null),
        };
        if (Retiring(ring))
        {
            items.Add(new AppAuthSigningKey(Load(ring.Key, ring.Generation - 1).Jwk.Kid, PreviousKey, DateTimeOffset.FromUnixTimeSeconds(ring.OverlapUntil)));
        }

        var rotatable = rotated is { } at ? at.AddSeconds(MinRotationSeconds) : DateTimeOffset.FromUnixTimeSeconds(ring.Now);
        return new AppAuthSigningKeys(items, rotated, rotatable);
    }

    private async ValueTask<StoredRingResult> LoadRingAsync(AppKey key, CancellationToken ct)
    {
        if (!Identifiers.IsValidDocumentId(key.Id))
        {
            return HostingError.Missing();
        }

        return await engine.GetDocumentAsync(database.DatabaseKey, HostingSchema.AuthKeys, key.Id, cancellationToken: ct) switch
        {
            StoredDocument document => Read(key, document),
            DocumentNotFound => new StoredRing(1, 0, 0, null),
            CollectionNotFound or EngineValidationFailure or StorageFailure => HostingError.Storage(),
        };
    }

    private static StoredRingResult Read(AppKey key, StoredDocument document)
    {
        var data = document.Data;
        if (!data.TryGetValue("app_id", out var app) || app.ValueKind != JsonValueKind.String || !app.ValueEquals(key.Id)
            || !data.TryGetValue("generation", out var generation) || !generation.TryGetInt32(out var value) || value is < 1 or > MaxGeneration
            || !data.TryGetValue("rotated_at", out var rotated) || !rotated.TryGetInt64(out var at))
        {
            return HostingError.Storage();
        }

        var overlap = data.TryGetValue("overlap_until", out var until) && until.TryGetInt64(out var stored) ? stored : at + OverlapSeconds;
        return new StoredRing(value, at, overlap, document.UpdatedAt.ToString("O", CultureInfo.InvariantCulture));
    }
}
