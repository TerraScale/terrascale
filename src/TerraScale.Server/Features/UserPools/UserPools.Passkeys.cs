using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Auth.Passkeys;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.UserPools;

public sealed partial class UserPools
{
    private const int MaxPasskeys = 20;
    private const string PasskeyRegisterKind = "passkey_register";
    private const string PasskeySignInKind = "passkey_sign_in";

    private static readonly TimeSpan PasskeyLifetime = TimeSpan.FromMinutes(5);
    private static readonly PoolError PasskeysOff = new(409, "passkeys_not_configured", "Set the passkeys settings of this user pool first.");
    private static readonly PoolError PasskeyRefused = new(401, "invalid_passkey", "The passkey could not be verified.");

    private static readonly PoolError PasskeyMissing = new(404, "passkey_not_found", "This user has no passkey with this ID.");

    private static readonly PoolError TooManyPasskeys = new(409, "too_many_passkeys", $"A user has at most {MaxPasskeys} passkeys.");

    private sealed record PoolChallenge(string Challenge, string? RpId = null);

    public ValueTask<PoolResult<PoolPasskeyStart>> StartPasskeyAsync(PoolContext pool, PoolPasskeyStartRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return WithAccessAsync<PoolPasskeyStart>(pool, request.AccessToken, fresh: true, async (state, access) =>
        {
            var chosen = await PasskeySetupAsync(state, request.RpId, cancellationToken);
            if (chosen is not PoolPasskeySettings setup)
            {
                return Fail(chosen);
            }

            if (LimitCeremonies(pool, "passkey", access.User.Id) is { } limited)
            {
                return limited;
            }

            var listed = await PasskeysOfAsync(pool, access.User.Id, cancellationToken);
            if (listed is not QueryResponse page)
            {
                return Fail(listed);
            }

            if (page.Items.Count >= MaxPasskeys)
            {
                return TooManyPasskeys;
            }

            var challenge = CryptoService.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
            var name = access.User.Text("email") ?? access.User.Text("username") ?? access.User.Id;
            return await StartCeremonyAsync(pool, PasskeyRegisterKind, access.User.Id, new PoolChallenge(challenge, setup.RpId), new
            {
                challenge,
                rp = new { id = setup.RpId, name = setup.RpName },
                user = new { id = CryptoService.Base64UrlEncode(Encoding.UTF8.GetBytes(access.User.Id)), name, displayName = access.User.Text("name") ?? name },
                pubKeyCredParams = new[] { new { type = "public-key", alg = WebAuthnVerifier.AlgEs256 }, new { type = "public-key", alg = WebAuthnVerifier.AlgRs256 } },
                excludeCredentials = page.Items.Select(static item => new { type = "public-key", id = item.Text("credential_id") }).ToArray(),
                authenticatorSelection = new { residentKey = "required", requireResidentKey = true, userVerification = "required" },
                timeout = (int)PasskeyLifetime.TotalMilliseconds,
                attestation = "none",
            });
        }, cancellationToken);
    }

    public ValueTask<PoolResult<PoolPasskey>> FinishPasskeyAsync(PoolContext pool, PoolPasskeyRegisterRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return WithAccessAsync<PoolPasskey>(pool, request.AccessToken, fresh: true, async (state, access) =>
        {
            var opened = await OpenTokenAsync(pool, PasskeyRegisterKind, request.ChallengeToken, cancellationToken);
            if (opened is not StoredDocument token || token.Text("subject") != access.User.Id || token.Read<PoolChallenge>("data") is not { } challenge)
            {
                return Fail(opened, InvalidToken) is { Status: >= 500 } unread ? unread : InvalidToken;
            }

            var chosen = await PasskeySetupAsync(state, challenge.RpId, cancellationToken);
            if (chosen is not PoolPasskeySettings setup)
            {
                return Fail(chosen);
            }

            var origin = Origin(setup, request.ClientDataJson);
            if (origin is null
                || WebAuthnVerifier.VerifyAttestation(challenge.Challenge, setup.RpId, origin, request.CredentialId, request.ClientDataJson, request.AttestationObject) is not VerifiedAttestation verified
                || !WebAuthnVerifier.TryReadCose(request.AttestationObject, out var cose, out var userVerified) || !userVerified)
            {
                return PasskeyRefused;
            }

            var listed = await PasskeysOfAsync(pool, access.User.Id, cancellationToken);
            if (listed is not QueryResponse page)
            {
                return Fail(listed);
            }

            if (page.Items.Count >= MaxPasskeys)
            {
                return TooManyPasskeys;
            }

            var id = NewId();
            var name = request.Name is { Length: > 0 and <= 80 } given && !given.Any(char.IsControl) ? given : "Passkey";
            var writes = new PoolWrites()
                .Delete(PoolSchema.Tokens, token)
                .Update(PoolSchema.Users, access.User, new() { ["password_legacy"] = access.User.Flag("password_legacy") })
                .Create(PoolSchema.Passkeys, id, PasskeyData(access.User.Id, verified, cose, name, Now(), setup.RpId));
            Record(writes, "passkey.added", access.User.Id, access.Session.Id);
            return await _storage.CommitAsync(pool.Key, writes) switch
            {
                PoolDone => new PoolPasskey(id, name, time.GetUtcNow(), null, setup.RpId),
                PoolError { Code: PoolStorage.DuplicateCode } => new PoolError(409, "passkey_exists", "This passkey is already registered in this user pool."),
                PoolError { Code: PoolStorage.ConflictCode } => InvalidToken,
                PoolError error => error,
            };
        }, cancellationToken);
    }

    public async ValueTask<PoolResult<PoolPasskeyStart>> StartPasskeySignInAsync(PoolContext pool, PoolStartRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (LimitAddress(pool, Clean(request.Client)) is { } limited)
        {
            return limited;
        }

        var loaded = await LoadAsync(pool, cancellationToken);
        if (loaded is not PoolState state)
        {
            return Fail(loaded);
        }

        var chosen = await PasskeySetupAsync(state, request.RpId, cancellationToken);
        if (chosen is not PoolPasskeySettings setup)
        {
            return Fail(chosen);
        }

        var challenge = CryptoService.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        return await StartCeremonyAsync(pool, PasskeySignInKind, "-", new PoolChallenge(challenge, setup.RpId), new
        {
            challenge,
            rpId = setup.RpId,
            allowCredentials = Array.Empty<object>(),
            userVerification = "required",
            timeout = (int)PasskeyLifetime.TotalMilliseconds,
        });
    }

    public async ValueTask<PoolResult<PoolSignInResponse>> FinishPasskeySignInAsync(PoolContext pool, PoolPasskeySignInRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var startedAt = Now();
        var loaded = await LoadAsync(pool, cancellationToken);
        if (loaded is not PoolState state)
        {
            return Fail(loaded);
        }

        var opened = await OpenTokenAsync(pool, PasskeySignInKind, request.ChallengeToken, cancellationToken);
        if (opened is not StoredDocument token || token.Read<PoolChallenge>("data") is not { } challenge)
        {
            return Fail(opened, InvalidToken);
        }

        var chosen = await PasskeySetupAsync(state, challenge.RpId, cancellationToken);
        if (chosen is not PoolPasskeySettings setup)
        {
            return Fail(chosen);
        }

        var found = await _storage.FindAsync(pool.Key, PoolSchema.Passkeys, cancellationToken, ("credential_id", request.CredentialId ?? string.Empty));
        if (found is not StoredDocument passkey)
        {
            return Fail(found, PasskeyRefused);
        }

        var origin = Origin(setup, request.ClientDataJson);
        if (origin is null || WebAuthnVerifier.VerifyAssertion(
            challenge.Challenge, setup.RpId, origin, (int)(passkey.Number("algorithm") ?? 0), passkey.Text("public_key") ?? string.Empty, passkey.Number("sign_count") ?? 0,
            request.ClientDataJson, request.AuthenticatorData, request.Signature) is not VerifiedAssertion { UserVerified: true } verified)
        {
            return PasskeyRefused;
        }

        var client = Clean(request.Client);
        return await IssueAsync(state, passkey.Text("user_id") ?? string.Empty, startedAt, ["passkey", "mfa"], client, created: false, (user, writes, _) =>
        {
            if (state.Settings.RequireVerifiedEmail && user.Text("email") is not null && !user.Flag("email_verified"))
            {
                return ValueTask.FromResult<PoolError?>(EmailNotVerified);
            }

            writes.Delete(PoolSchema.Tokens, token)
                .Update(PoolSchema.Passkeys, passkey, new() { ["sign_count"] = verified.SignCount, ["used_at"] = Now() });
            return ValueTask.FromResult<PoolError?>(null);
        }, cancellationToken) switch
        {
            PoolSignInResponse signedIn => signedIn,
            PoolError { Code: PoolStorage.ConflictCode } => InvalidToken,
            PoolError error => error,
        };
    }

    public async ValueTask<PoolResult<PoolPasskeyList>> ListPasskeysAsync(PoolContext pool, string userId, CancellationToken cancellationToken)
    {
        var found = await _storage.GetAsync(pool.Key, PoolSchema.Users, userId, cancellationToken);
        if (found is not StoredDocument)
        {
            return Fail(found, UserMissing);
        }

        return await PasskeysOfAsync(pool, userId, cancellationToken) switch
        {
            QueryResponse page => new PoolPasskeyList([.. page.Items.Select(ToPasskey)]),
            PoolError error => error,
        };
    }

    public ValueTask<PoolResult<PoolDone>> DeletePasskeyAsync(PoolContext pool, string userId, string passkeyId, CancellationToken cancellationToken) =>
        RetryAsync<PoolDone>(async () =>
        {
            var found = await _storage.GetAsync(pool.Key, PoolSchema.Passkeys, passkeyId, cancellationToken);
            if (found is not StoredDocument passkey || passkey.Text("user_id") != userId)
            {
                return found is PoolError error ? error : PasskeyMissing;
            }

            var writes = new PoolWrites().Delete(PoolSchema.Passkeys, passkey);
            Record(writes, "passkey.removed", userId);
            return await _storage.CommitAsync(pool.Key, writes);
        });

    private ValueTask<PoolResult<QueryResponse>> PasskeysOfAsync(PoolContext pool, string userId, CancellationToken cancellationToken) =>
        _storage.QueryAsync(pool.Key, PoolSchema.Passkeys, new QueryRequest(PoolStorage.Eq("user_id", userId), [new SortSpec("added_at")], Limit: 100, IncludeTotal: false), cancellationToken);

    private async ValueTask<PoolResult<PoolPasskeyStart>> StartCeremonyAsync(PoolContext pool, string kind, string subject, PoolChallenge challenge, object options)
    {
        var writes = new PoolWrites();
        var token = AddToken(writes, kind, subject, challenge, PasskeyLifetime);
        return await _storage.CommitAsync(pool.Key, writes) switch
        {
            PoolDone => new PoolPasskeyStart(token, JsonSerializer.SerializeToElement(options, ServerJson.Options), time.GetUtcNow() + PasskeyLifetime),
            PoolError error => error,
        };
    }

    private static Dictionary<string, object?> PasskeyData(string userId, VerifiedAttestation verified, string cose, string name, long at, string? rpId) => new(StringComparer.Ordinal)
    {
        ["user_id"] = userId,
        ["credential_id"] = verified.CredentialId,
        ["algorithm"] = verified.Algorithm,
        ["public_key"] = verified.PublicKeySpki,
        ["cose"] = cose,
        ["sign_count"] = verified.SignCount,
        ["name"] = name,
        ["added_at"] = at,
        ["rp_id"] = rpId,
    };

    private static PoolPasskey ToPasskey(StoredDocument item) =>
        new(item.Id, item.Text("name") ?? string.Empty, item.Time("added_at") ?? item.CreatedAt, item.Time("used_at"), item.Text("rp_id"));

    private static string? Origin(PoolPasskeySettings setup, string? clientDataJson)
    {
        if (clientDataJson is not { Length: > 0 and <= 8192 } || !CryptoService.TryBase64UrlDecode(clientDataJson, out var bytes))
        {
            return null;
        }

        try
        {
            using var data = JsonDocument.Parse(bytes);
            return data.RootElement.ValueKind == JsonValueKind.Object && data.RootElement.TryGetProperty("origin", out var origin) && origin.ValueKind == JsonValueKind.String
                ? setup.Origins.FirstOrDefault(allowed => allowed == origin.GetString())
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
