using System.Security.Cryptography;
using System.Text;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Auth.Mfa;

namespace TerraScale.Server.Features.UserPools;

public sealed partial class UserPools
{
    private const int CodesPerChallenge = 5;
    private const string OwnRecovery = "own:";
    private const string ImportedRecovery = "sha256:";
    private const string ExportedRecovery = "terrascale:";

    private static readonly TimeSpan MfaLifetime = TimeSpan.FromMinutes(5);
    private static readonly PoolError WrongCode = new(401, "invalid_code", "The code is wrong or was already used.");
    private static readonly PoolError MfaOff = new(409, "mfa_not_enabled", "This user has no authenticator app.");

    private readonly record struct PoolFactor(Dictionary<string, object?> Changes, string Method);

    public async ValueTask<PoolResult<PoolSignInResponse>> FinishMfaAsync(PoolContext pool, PoolMfaSignInRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var startedAt = Now();
        var loaded = await LoadAsync(pool, cancellationToken);
        if (loaded is not PoolState state)
        {
            return Fail(loaded);
        }

        var opened = await OpenTokenAsync(pool, MfaKind, request.ChallengeToken, cancellationToken);
        if (opened is not StoredDocument first)
        {
            return Fail(opened, InvalidToken);
        }

        var userId = first.Text("subject") ?? string.Empty;
        using var turn = await _gates.AcquireAsync($"mfa:{pool.Key}:{userId}", cancellationToken);
        opened = await OpenTokenAsync(pool, MfaKind, request.ChallengeToken, cancellationToken);
        if (opened is not StoredDocument token)
        {
            return Fail(opened, InvalidToken);
        }

        var keys = FailureKeys("mfa", userId, null);
        if (await LockedAsync(pool, keys, cancellationToken) is { } locked)
        {
            return locked;
        }

        var client = Clean(request.Client);
        var found = await _storage.GetAsync(pool.Key, PoolSchema.Users, userId, cancellationToken);
        if (found is not StoredDocument user)
        {
            return Fail(found, InvalidToken);
        }

        if (MatchFactor(user, request.Code) is null)
        {
            var spent = await SpendAttemptAsync(pool, token);
            return spent is { } unsaved ? unsaved : await FailAsync(pool, keys, "sign_in.second_factor_failed", userId, client, WrongCode, cancellationToken);
        }

        var methods = token.Read<PoolMethods>("data")?.Methods ?? ["pwd"];
        var issued = await IssueAsync(state, userId, startedAt, [.. methods, "mfa"], client, created: false, (current, writes, changes) =>
        {
            if (MatchFactor(current, request.Code) is not { } factor)
            {
                return ValueTask.FromResult<PoolError?>(WrongCode);
            }

            foreach (var (field, value) in factor.Changes)
            {
                changes[field] = value;
            }

            writes.Delete(PoolSchema.Tokens, token);
            Forgive(writes, keys);
            if (factor.Method == "recovery_code")
            {
                Record(writes, "mfa.recovery_code_used", userId, client: client);
            }

            return ValueTask.FromResult<PoolError?>(null);
        }, cancellationToken);
        return issued is PoolError { Code: PoolStorage.ConflictCode } ? InvalidToken : issued;
    }

    public ValueTask<PoolResult<PoolTotpSetup>> StartTotpAsync(PoolContext pool, string accessToken, CancellationToken cancellationToken) =>
        WithAccessAsync<PoolTotpSetup>(pool, accessToken, fresh: true, async (state, access) =>
        {
            if (access.User.Text("mfa_secret") is not null)
            {
                return new PoolError(409, "mfa_already_enabled", "This user already has an authenticator app. Remove it first.");
            }

            var secret = TotpCodec.Base32Encode(TotpCodec.GenerateSecret());
            var writes = new PoolWrites().Update(PoolSchema.Users, access.User, new() { ["mfa_pending"] = crypto.EncryptSecret(secret) });
            var issuer = Uri.EscapeDataString(state.Settings.DisplayName is { Length: > 0 } name ? name : state.Pool.Name);
            var label = Uri.EscapeDataString(access.User.Text("email") ?? access.User.Text("username") ?? access.User.Id);
            return await _storage.CommitAsync(pool.Key, writes) switch
            {
                PoolDone => new PoolTotpSetup(secret, $"otpauth://totp/{issuer}:{label}?secret={secret}&issuer={issuer}&digits={TotpCodec.Digits}&period={TotpCodec.PeriodSeconds}"),
                PoolError error => error,
            };
        }, cancellationToken);

    public ValueTask<PoolResult<PoolRecoveryCodes>> ConfirmTotpAsync(PoolContext pool, PoolCodeRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return WithCodeAsync<PoolRecoveryCodes>(pool, request.AccessToken, fresh: false, async access =>
        {
            if (access.User.Text("mfa_pending") is not { } pending || crypto.DecryptSecret(pending) is not string secret
                || !TotpCodec.TryBase32Decode(secret, out var bytes))
            {
                return new PoolError(409, "mfa_not_started", "Start the setup of the authenticator app first.");
            }

            if (TotpCodec.MatchStep(bytes, request.Code?.Trim() ?? string.Empty, TotpCodec.TimeStep(time.GetUtcNow()), 0) is not { } step)
            {
                return WrongCode;
            }

            var codes = TotpCodec.GenerateRecoveryCodes();
            var writes = new PoolWrites().Update(PoolSchema.Users, access.User, new()
            {
                ["mfa_secret"] = pending,
                ["mfa_pending"] = null,
                ["mfa_step"] = step,
                ["mfa_recovery"] = codes.Select(HashRecovery).ToArray(),
            });
            if (await RevokeSessionsAsync(pool, writes, access.User.Id, "mfa_enabled", access.Session.Id, cancellationToken) is { } unread)
            {
                return unread;
            }

            Record(writes, "mfa.enabled", access.User.Id, access.Session.Id);
            return await CommitAsync(pool, writes, cancellationToken) switch
            {
                PoolDone => new PoolRecoveryCodes(codes),
                PoolError error => error,
            };
        }, cancellationToken);
    }

    public ValueTask<PoolResult<PoolRecoveryCodes>> RenewRecoveryCodesAsync(PoolContext pool, PoolCodeRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return WithCodeAsync<PoolRecoveryCodes>(pool, request.AccessToken, fresh: true, async access =>
        {
            if (access.User.Text("mfa_secret") is null)
            {
                return MfaOff;
            }

            if (MatchFactor(access.User, request.Code) is not { } factor)
            {
                return WrongCode;
            }

            var codes = TotpCodec.GenerateRecoveryCodes();
            factor.Changes["mfa_recovery"] = codes.Select(HashRecovery).ToArray();
            var writes = new PoolWrites().Update(PoolSchema.Users, access.User, factor.Changes);
            Record(writes, "mfa.recovery_codes_renewed", access.User.Id, access.Session.Id);
            return await _storage.CommitAsync(pool.Key, writes) switch
            {
                PoolDone => new PoolRecoveryCodes(codes),
                PoolError error => error,
            };
        }, cancellationToken);
    }

    public ValueTask<PoolResult<PoolUser>> DisableTotpAsync(PoolContext pool, PoolCodeRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return WithCodeAsync<PoolUser>(pool, request.AccessToken, fresh: true, async access =>
        {
            if (access.User.Text("mfa_secret") is null)
            {
                return MfaOff;
            }

            return MatchFactor(access.User, request.Code) is null ? WrongCode : await RemoveTotpAsync(pool, access.User, cancellationToken);
        }, cancellationToken);
    }

    public ValueTask<PoolResult<PoolUser>> RemoveUserTotpAsync(PoolContext pool, string userId, CancellationToken cancellationToken) =>
        RetryAsync<PoolUser>(async () =>
            await _storage.GetAsync(pool.Key, PoolSchema.Users, userId, cancellationToken) switch
            {
                StoredDocument user => await RemoveTotpAsync(pool, user, cancellationToken),
                PoolMissing => UserMissing,
                PoolError error => error,
            });

    private sealed record PoolMethods(string[] Methods);

    private async ValueTask<PoolResult<PoolUser>> RemoveTotpAsync(PoolContext pool, StoredDocument user, CancellationToken cancellationToken)
    {
        var writes = new PoolWrites().Update(PoolSchema.Users, user, new()
        {
            ["mfa_secret"] = null,
            ["mfa_pending"] = null,
            ["mfa_step"] = null,
            ["mfa_recovery"] = null,
        });
        Record(writes, "mfa.disabled", user.Id);
        return await _storage.CommitAsync(pool.Key, writes) switch
        {
            PoolDone => await GetUserAsync(pool, user.Id, cancellationToken),
            PoolError error => error,
        };
    }

    private ValueTask<PoolResult<T>> WithAccessAsync<T>(
        PoolContext pool, string accessToken, bool fresh, Func<PoolState, PoolAccess, ValueTask<PoolResult<T>>> action, CancellationToken cancellationToken)
        where T : notnull =>
        RetryAsync<T>(async () =>
        {
            var loaded = await LoadAsync(pool, cancellationToken);
            if (loaded is not PoolState state)
            {
                return Fail(loaded);
            }

            var outcome = await AccessAsync(state, accessToken, fresh, cancellationToken);
            return outcome is PoolAccess access ? await action(state, access) : Fail(outcome);
        });

    private ValueTask<PoolResult<T>> WithCodeAsync<T>(
        PoolContext pool, string accessToken, bool fresh, Func<PoolAccess, ValueTask<PoolResult<T>>> action, CancellationToken cancellationToken)
        where T : notnull =>
        WithAccessAsync<T>(pool, accessToken, fresh, async (_, access) =>
        {
            var keys = FailureKeys("mfa", access.User.Id, null);
            using var turn = await _gates.AcquireAsync($"mfa:{pool.Key}:{access.User.Id}", cancellationToken);
            if (await LockedAsync(pool, keys, cancellationToken) is { } locked)
            {
                return locked;
            }

            var result = await action(access);
            return result is PoolError { Code: "invalid_code" }
                ? await FailAsync(pool, keys, "mfa.code_failed", access.User.Id, null, WrongCode, cancellationToken)
                : result;
        }, cancellationToken);

    private async ValueTask<PoolError?> SpendAttemptAsync(PoolContext pool, StoredDocument token)
    {
        var attempts = (token.Number("attempts") ?? 0) + 1;
        var writes = new PoolWrites();
        _ = attempts >= CodesPerChallenge
            ? writes.Delete(PoolSchema.Tokens, token)
            : writes.Update(PoolSchema.Tokens, token, new() { ["attempts"] = attempts });
        return await _storage.CommitAsync(pool.Key, writes) switch
        {
            PoolDone or PoolError { Code: PoolStorage.ConflictCode } => null,
            PoolError error => error,
        };
    }

    private PoolFactor? MatchFactor(StoredDocument user, string? value)
    {
        var code = value?.Trim() ?? string.Empty;
        if (code.Length is 0 or > 64 || user.Text("mfa_secret") is not { } sealedSecret)
        {
            return null;
        }

        if (TotpCodec.IsTotpShape(code) && crypto.DecryptSecret(sealedSecret) is string secret && TotpCodec.TryBase32Decode(secret, out var bytes)
            && TotpCodec.MatchStep(bytes, code, TotpCodec.TimeStep(time.GetUtcNow()), user.Number("mfa_step") ?? 0) is { } step)
        {
            return new PoolFactor(new(StringComparer.Ordinal) { ["mfa_step"] = step }, "totp");
        }

        var stored = user.Read<string[]>("mfa_recovery") ?? [];
        string[] imported = [Imported(code), Imported(code.Replace("-", string.Empty, StringComparison.Ordinal).ToUpperInvariant())];
        var candidates = TotpCodec.NormalizeRecoveryCode(code) is { } own ? [HashRecovery(own), .. imported] : imported;
        var used = -1;
        for (var i = 0; i < stored.Length; i++)
        {
            foreach (var candidate in candidates)
            {
                if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(stored[i]), Encoding.ASCII.GetBytes(candidate)))
                {
                    used = i;
                }
            }
        }

        return used < 0 ? null : new PoolFactor(new(StringComparer.Ordinal) { ["mfa_recovery"] = stored.Where((_, index) => index != used).ToArray() }, "recovery_code");
    }

    private static string ExportRecovery(string stored) =>
        stored.StartsWith(ImportedRecovery, StringComparison.Ordinal) ? stored[ImportedRecovery.Length..] : ExportedRecovery + stored[OwnRecovery.Length..];

    private static string? ReadRecovery(string? given)
    {
        var own = given?.StartsWith(ExportedRecovery, StringComparison.Ordinal) == true;
        var hash = own ? given![ExportedRecovery.Length..] : given;
        return hash is { Length: 64 } && hash.All(char.IsAsciiHexDigit) ? (own ? OwnRecovery : ImportedRecovery) + hash.ToLowerInvariant() : null;
    }

    private string HashRecovery(string code) => OwnRecovery + crypto.HashToken(code);

    private static string Imported(string code) => ImportedRecovery + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(code)));
}
