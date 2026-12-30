using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.UserPools;

public sealed record PoolContext(string ProjectId, string OwnerId, string Name, string Key, DatabaseInfo Database);

internal sealed record PoolState(PoolContext Pool, PoolSettings Settings, PoolSecrets Secrets, PoolLegacyWork Legacy, StoredDocument Document);

public sealed partial class UserPools(
    DocumentEngine engine,
    CryptoService crypto,
    ServerConfig config,
    PoolPasswords passwords,
    SocialAuthAdapter social,
    TimeProvider time,
    ILogger<UserPools> logger) : IDisposable
{
    private const int MaxAttempts = 6;

    private readonly PoolStorage _storage = new(engine);
    private readonly KeyedGatePool _gates = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _revocationSignals = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _prepared = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _cleaned = new(StringComparer.Ordinal);
    private readonly PoolLimiter _limiter = new(time);

    public string Issuer(string projectId, string pool) =>
        $"{config.Oidc.Issuer.TrimEnd('/')}/projects/{projectId}/user-pools/{pool}";

    public void Dispose() => _gates.Dispose();

    public async ValueTask<PoolResult<PoolDone>> PrepareAsync(PoolContext pool, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pool);
        if (_prepared.TryGetValue(pool.Key, out var prepared) && prepared == pool.Database.Id)
        {
            return new PoolDone();
        }

        if (await engine.CreateCollectionsAsync(pool.Key, PoolSchema.Collections(), skipExisting: true, cancellationToken) is StorageFailure failure)
        {
            return PoolStorage.Failed(failure);
        }

        if (await AddMissingFieldsAsync(pool, cancellationToken) is { } outdated)
        {
            return outdated;
        }

        var existing = await _storage.GetAsync(pool.Key, PoolSchema.Pool, PoolSchema.SettingsId, cancellationToken);
        if (existing is PoolError unread)
        {
            return unread;
        }

        if (existing is PoolMissing)
        {
            var secrets = new PoolSecrets(
                [PoolTokens.NewKey(time.GetUtcNow())],
                Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
                new Dictionary<string, PoolProviderInput>(StringComparer.Ordinal));
            var writes = new PoolWrites()
                .Create(PoolSchema.Pool, PoolSchema.SettingsId, new()
                {
                    ["settings"] = new PoolSettings(),
                    ["secrets"] = Seal(secrets),
                    ["legacy_sha1"] = 0,
                    ["legacy_sha256"] = 0,
                    ["legacy_sha512"] = 0,
                })
                .Create(PoolSchema.Pool, PoolSchema.CounterId, new() { ["sequence"] = 0 });
            if (await _storage.CommitAsync(pool.Key, writes) is PoolError { Code: not PoolStorage.DuplicateCode } refused)
            {
                return refused;
            }
        }

        await passwords.WarmAsync();
        _prepared[pool.Key] = pool.Database.Id;
        return new PoolDone();
    }

    private async ValueTask<PoolError?> AddMissingFieldsAsync(PoolContext pool, CancellationToken cancellationToken)
    {
        using var gate = await _gates.AcquireAsync("prepare:" + pool.Key, cancellationToken);
        switch (await engine.GetCollectionAsync(pool.Key, PoolSchema.Passkeys, cancellationToken))
        {
            case CollectionDefinition passkeys when passkeys.Fields.Any(static field => field.Name == PoolSchema.PasskeyRpId.Name):
                return null;
            case StorageFailure failure:
                return PoolStorage.Failed(failure);
            case CollectionDefinition or CollectionNotFound:
                break;
        }

        return await engine.AddFieldAsync(pool.Key, PoolSchema.Passkeys, PoolSchema.PasskeyRpId, cancellationToken) switch
        {
            CollectionDefinition => null,
            StorageFailure failure => PoolStorage.Failed(failure),
            CollectionNotFound or EngineValidationFailure or UniqueConstraintFailure or ForeignKeyFailure =>
                new PoolError(503, "user_pool_not_ready", "This user pool is still being prepared. Try again.", TimeSpan.FromSeconds(1)),
        };
    }

    public async ValueTask<PoolResult<UserPoolInfo>> DescribeAsync(PoolContext pool, CancellationToken cancellationToken) =>
        await LoadAsync(pool, cancellationToken) switch
        {
            PoolState state => Describe(state),
            PoolError error => error,
        };

    public ValueTask<PoolResult<UserPoolInfo>> UpdateSettingsAsync(PoolContext pool, PoolSettingsInput input, CancellationToken cancellationToken) =>
        RetryAsync<UserPoolInfo>(async () =>
        {
            ArgumentNullException.ThrowIfNull(input);
            var loaded = await LoadAsync(pool, cancellationToken);
            if (loaded is not PoolState state)
            {
                return Fail(loaded);
            }

            var settings = PoolRules.Merge(state.Settings, input);
            if (PoolRules.Problem(settings, input.Providers) is { } problem)
            {
                return Invalid(problem);
            }

            var providers = new Dictionary<string, PoolProviderInput>(state.Secrets.Providers, StringComparer.Ordinal);
            foreach (var (name, provider) in input.Providers ?? new Dictionary<string, PoolProviderInput?>())
            {
                if (provider is null)
                {
                    providers.Remove(name);
                }
                else
                {
                    providers[name] = provider;
                }
            }

            var secrets = state.Secrets with { Providers = providers };
            var writes = new PoolWrites().Update(PoolSchema.Pool, state.Document, new() { ["settings"] = settings, ["secrets"] = Seal(secrets) });
            if (settings.Passkeys is { } main)
            {
                switch (await _storage.FindAsync(pool.Key, PoolSchema.PasskeyDomains, cancellationToken, ("rp_id", main.RpId)))
                {
                    case StoredDocument replaced:
                        writes.Delete(PoolSchema.PasskeyDomains, replaced);
                        break;
                    case PoolError unread:
                        return unread;
                    case PoolMissing:
                        break;
                }
            }

            var committed = await _storage.CommitAsync(pool.Key, writes);
            return committed is PoolError refused ? refused : Describe(state with { Settings = settings, Secrets = secrets });
        });

    public ValueTask<PoolResult<PoolJwks>> RotateKeysAsync(PoolContext pool, CancellationToken cancellationToken) =>
        RetryAsync<PoolJwks>(async () =>
        {
            var loaded = await LoadAsync(pool, cancellationToken);
            if (loaded is not PoolState state)
            {
                return Fail(loaded);
            }

            var now = time.GetUtcNow();
            var kept = state.Secrets.Keys
                .Select(key => key.RetiredAt is null ? key with { RetiredAt = now.ToUnixTimeMilliseconds() } : key)
                .Where(key => key.RetiredAt > now.AddSeconds(-2 * PoolRules.MaxAccessTokenSeconds).ToUnixTimeMilliseconds());
            var secrets = state.Secrets with { Keys = [PoolTokens.NewKey(now), .. kept] };
            if (secrets.Keys.Count > PoolRules.MaxSigningKeys)
            {
                return new PoolError(429, "rotation_too_soon", "The keys were rotated several times within two hours. Wait before the next rotation.", TimeSpan.FromMinutes(30));
            }

            var writes = new PoolWrites()
                .Update(PoolSchema.Pool, state.Document, new() { ["secrets"] = Seal(secrets) });
            Record(writes, "pool.keys_rotated");
            return await _storage.CommitAsync(pool.Key, writes) switch
            {
                PoolDone => Jwks(secrets),
                PoolError error => error,
            };
        });

    public async ValueTask<PoolResult<PoolJwks>> JwksAsync(PoolContext pool, CancellationToken cancellationToken) =>
        await LoadAsync(pool, cancellationToken) switch
        {
            PoolState state => Jwks(state.Secrets),
            PoolError error => error,
        };

    private static PoolJwks Jwks(PoolSecrets secrets) => new([.. secrets.Keys.Select(PoolTokens.PublicKey)]);

    private readonly union PoolLoaded(PoolState, PoolError);

    private async ValueTask<PoolLoaded> LoadAsync(PoolContext pool, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pool);
        CleanSoon(pool);
        return await _storage.GetAsync(pool.Key, PoolSchema.Pool, PoolSchema.SettingsId, cancellationToken) switch
        {
            StoredDocument document => Open(pool, document),
            PoolMissing => new PoolError(503, "user_pool_not_ready", "This user pool is still being prepared. Create it again to finish.", TimeSpan.FromSeconds(1)),
            PoolError error => error,
        };
    }

    private PoolLoaded Open(PoolContext pool, StoredDocument document)
    {
        var secrets = document.Text("secrets") is { } sealedText && crypto.DecryptSecret(sealedText) is string text
            ? JsonSerializer.Deserialize<PoolSecrets>(text, ServerJson.Options)
            : null;
        return secrets is { Keys.Count: > 0 } && document.Read<PoolSettings>("settings") is { } settings
            ? new PoolState(
                pool,
                settings,
                secrets,
                new PoolLegacyWork((int)(document.Number("legacy_sha1") ?? 0), (int)(document.Number("legacy_sha256") ?? 0), (int)(document.Number("legacy_sha512") ?? 0)),
                document)
            : new PoolError(503, "user_pool_unavailable", "The secrets of this user pool could not be opened.");
    }

    private string Seal(PoolSecrets secrets) => crypto.EncryptSecret(JsonSerializer.Serialize(secrets, ServerJson.Options));

    private UserPoolInfo Describe(PoolState state) => new(
        state.Pool.Name,
        state.Pool.ProjectId,
        Issuer(state.Pool.ProjectId, state.Pool.Name),
        state.Pool.Database.Regions,
        state.Pool.Database.CreatedAt,
        state.Settings,
        state.Secrets.Providers.ToDictionary(static pair => pair.Key, static pair => pair.Value.ClientId, StringComparer.Ordinal));

    private async ValueTask<PoolResult<T>> RetryAsync<T>(Func<ValueTask<PoolResult<T>>> attempt)
        where T : notnull
    {
        for (var i = 1; ; i++)
        {
            var result = await attempt();
            if (i == MaxAttempts || result is not PoolError { Code: PoolStorage.ConflictCode })
            {
                return result;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(1, 5 * i)), time);
        }
    }

    private async ValueTask<PoolResult<PoolDone>> CommitAsync(PoolContext pool, PoolWrites writes, CancellationToken cancellationToken)
    {
        if (writes.Revoked.Count == 0)
        {
            return await _storage.CommitAsync(pool.Key, writes);
        }

        using var gate = await _gates.AcquireAsync("revocations:" + pool.Key, cancellationToken);
        var counter = await _storage.GetAsync(pool.Key, PoolSchema.Pool, PoolSchema.CounterId, cancellationToken);
        if (counter is not StoredDocument current)
        {
            return counter is PoolError error ? error : PoolStorage.Conflict;
        }

        var sequence = current.Number("sequence") ?? 0;
        var at = Now();
        foreach (var revoked in writes.Revoked)
        {
            sequence++;
            writes.Create(PoolSchema.Revocations, null, new()
            {
                ["sequence"] = sequence,
                ["session_id"] = revoked.SessionId,
                ["user_id"] = revoked.UserId,
                ["reason"] = revoked.Reason,
                ["at"] = at,
            });
        }

        writes.Update(PoolSchema.Pool, current, new() { ["sequence"] = sequence });
        var committed = await _storage.CommitAsync(pool.Key, writes);
        if (committed is PoolDone && _revocationSignals.TryRemove(pool.Key, out var waiting))
        {
            waiting.TrySetResult();
        }

        return committed;
    }

    private long Now() => time.GetUtcNow().ToUnixTimeMilliseconds();

    private static string NewId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    private static PoolError Invalid(string message) => new(400, "validation_error", message);

    private static PoolError Fail(PoolLoaded loaded) => loaded switch
    {
        PoolError error => error,
        PoolState => PoolStorage.Conflict,
    };

    private static PoolError Fail(PoolFound found, PoolError missing) => found switch
    {
        PoolError error => error,
        PoolMissing => missing,
        StoredDocument => PoolStorage.Conflict,
    };

    private static PoolError Fail<T>(PoolResult<T> result)
        where T : notnull => result is PoolError error ? error : PoolStorage.Conflict;
}
