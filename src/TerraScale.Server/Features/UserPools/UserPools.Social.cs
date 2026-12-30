using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.UserPools;

public sealed partial class UserPools
{
    private const string SocialKind = "social";

    private static readonly TimeSpan SocialLifetime = TimeSpan.FromMinutes(10);

    private sealed record PoolSocialState(string Provider, string RedirectUri, string Verifier);

    public async ValueTask<PoolResult<PoolSocialStart>> StartSocialAsync(PoolContext pool, string provider, PoolSocialStartRequest request, CancellationToken cancellationToken)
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

        if (Provider(state, provider) is not { } settings)
        {
            return ProviderMissing;
        }

        if (!state.Settings.RedirectUris.Contains(request.RedirectUri, StringComparer.Ordinal))
        {
            return new PoolError(400, "redirect_uri_not_allowed", "Add this exact URL to redirectUris of the user pool first.");
        }

        var verifier = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(48));
        var writes = new PoolWrites();
        var token = AddToken(writes, SocialKind, "-", new PoolSocialState(provider, request.RedirectUri, crypto.EncryptSecret(verifier)), SocialLifetime);
        var challenge = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return await _storage.CommitAsync(pool.Key, writes) switch
        {
            PoolDone => new PoolSocialStart(
                SocialAuthAdapter.AuthorizationUrl(new SocialProviderReady(provider, settings), token, challenge, request.RedirectUri), token, time.GetUtcNow() + SocialLifetime),
            PoolError error => error,
        };
    }

    public async ValueTask<PoolResult<PoolSignInResponse>> FinishSocialAsync(PoolContext pool, string provider, PoolSocialFinishRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var startedAt = Now();
        var loaded = await LoadAsync(pool, cancellationToken);
        if (loaded is not PoolState state)
        {
            return Fail(loaded);
        }

        if (Provider(state, provider) is not { } settings)
        {
            return ProviderMissing;
        }

        var opened = await OpenTokenAsync(pool, SocialKind, request.State, cancellationToken);
        if (opened is not StoredDocument token || token.Read<PoolSocialState>("data") is not { } started || started.Provider != provider
            || crypto.DecryptSecret(started.Verifier) is not string verifier)
        {
            return Fail(opened, InvalidToken) is { Status: >= 500 } unread ? unread : InvalidToken;
        }

        var used = await _storage.CommitAsync(pool.Key, new PoolWrites().Delete(PoolSchema.Tokens, token));
        if (used is not PoolDone)
        {
            return used is PoolError { Code: PoolStorage.ConflictCode } ? InvalidToken : Fail(used);
        }

        if (request.Code is not { Length: > 0 and <= 2048 })
        {
            return InvalidToken;
        }

        var client = Clean(request.Client);
        return await social.ExchangeAsync(new SocialProviderReady(provider, settings), request.Code, verifier, started.RedirectUri, cancellationToken) switch
        {
            SocialUserProfile profile => await SignInWithProfileAsync(state, profile, startedAt, client, cancellationToken),
            SocialProviderUnsupported or SocialProviderNotConfigured => ProviderMissing,
            SocialUpstreamFailure => new PoolError(502, "provider_failed", "The sign-in provider did not accept the code or did not answer. Start again."),
        };
    }

    private async ValueTask<PoolResult<PoolSignInResponse>> SignInWithProfileAsync(PoolState state, SocialUserProfile profile, long startedAt, PoolClient? client, CancellationToken cancellationToken)
    {
        var resolved = await RetryAsync<PoolResolvedUser>(async () => await ResolveSocialAsync(state, profile, client, cancellationToken));
        if (resolved is not PoolResolvedUser match)
        {
            return Fail(resolved);
        }

        return await SignInResolvedAsync(state, match, profile.Provider, startedAt, client, cancellationToken);
    }

    private async ValueTask<PoolResult<PoolSignInResponse>> SignInResolvedAsync(
        PoolState state, PoolResolvedUser match, string method, long startedAt, PoolClient? client, CancellationToken cancellationToken)
    {
        var found = await _storage.GetAsync(state.Pool.Key, PoolSchema.Users, match.Id, cancellationToken);
        if (found is not StoredDocument user)
        {
            return Fail(found, InvalidCredentials);
        }

        if (user.Number("disabled_at") is not null)
        {
            return InvalidCredentials;
        }

        if (state.Settings.RequireVerifiedEmail && user.Text("email") is not null && !user.Flag("email_verified"))
        {
            return EmailNotVerified;
        }

        return user.Text("mfa_secret") is not null
            ? await ChallengeAsync(state.Pool, user, startedAt, [method], client, null, [], cancellationToken)
            : await IssueAsync(state, user.Id, startedAt, [method], client, match.Created, static (current, _, _) =>
                ValueTask.FromResult<PoolError?>(current.Text("mfa_secret") is null ? null : InvalidCredentials), cancellationToken);
    }

    private readonly record struct PoolResolvedUser(string Id, bool Created);

    private async ValueTask<PoolResult<PoolResolvedUser>> ResolveSocialAsync(PoolState state, SocialUserProfile profile, PoolClient? client, CancellationToken cancellationToken)
    {
        var pool = state.Pool;
        switch (await _storage.FindAsync(pool.Key, PoolSchema.Identities, cancellationToken, ("provider", profile.Provider), ("subject", profile.ProviderUserId)))
        {
            case StoredDocument identity:
                return new PoolResolvedUser(identity.Text("user_id") ?? string.Empty, false);
            case PoolError error:
                return error;
            case PoolMissing:
                break;
        }

        if (PoolRules.Email(profile.Email) is not { } email || !profile.EmailVerified)
        {
            return new PoolError(403, "provider_email_not_verified", "The provider did not confirm an email for this account.");
        }

        var writes = new PoolWrites();
        var same = await _storage.FindAsync(pool.Key, PoolSchema.Users, cancellationToken, ("email", email));
        var id = string.Empty;
        var created = false;
        switch (same)
        {
            case PoolError error:
                return error;
            case StoredDocument user when !user.Flag("email_verified"):
                return new PoolError(409, "email_taken", "A user of this pool has this email but never confirmed it. Sign in with the password or reset it first.");
            case StoredDocument user:
                id = user.Id;
                writes.Update(PoolSchema.Users, user, new() { ["email_verified"] = true });
                break;
            case PoolMissing:
                if (!state.Settings.SignUpEnabled)
                {
                    return new PoolError(403, "sign_up_disabled", "Sign-up is turned off for this user pool.");
                }

                id = NewId();
                created = true;
                writes.Create(PoolSchema.Users, id, new()
                {
                    ["email"] = email,
                    ["email_verified"] = true,
                    ["name"] = PoolRules.IsName(profile.Name) ? profile.Name : null,
                    ["password_legacy"] = false,
                    ["joined_at"] = Now(),
                });
                Record(writes, "user.signed_up", id, client: client, detail: profile.Provider);
                break;
        }

        writes.Create(PoolSchema.Identities, null, new() { ["user_id"] = id, ["provider"] = profile.Provider, ["subject"] = profile.ProviderUserId });
        Record(writes, "identity.linked", id, client: client, detail: profile.Provider);
        return await _storage.CommitAsync(pool.Key, writes) switch
        {
            PoolDone => new PoolResolvedUser(id, created),
            PoolError { Code: PoolStorage.DuplicateCode } => PoolStorage.Conflict,
            PoolError error => error,
        };
    }

    private static readonly PoolError ProviderMissing = new(404, "provider_not_configured", "This user pool has no credentials for this sign-in provider.");

    private static SocialProviderConfig? Provider(PoolState state, string provider) =>
        state.Secrets.Providers.TryGetValue(provider, out var input) ? new SocialProviderConfig(input.ClientId, input.ClientSecret) : null;
}
