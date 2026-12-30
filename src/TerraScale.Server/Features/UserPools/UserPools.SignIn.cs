using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Server.Features.UserPools;

public sealed partial class UserPools
{
    private const int FailuresPerClient = 10;
    private const int FailuresPerIdentifier = 50;
    private const int SignInsPerAddress = 60;
    private const int MailsPerClient = 5;
    private const int MailsPerIdentifier = 20;

    private const string VerifyEmailKind = "verify_email";
    private const string ResetPasswordKind = "reset_password";
    private const string DecoyKind = "decoy";
    private const string UnknownUserEvent = "unknown_user.attempt";
    private const string MfaKind = "mfa";
    private const string FactorsRemovedEvent = "user.unverified_factors_removed";

    private static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan VerifyEmailLifetime = TimeSpan.FromDays(1);
    private static readonly TimeSpan ResetPasswordLifetime = TimeSpan.FromMinutes(30);

    private static readonly PoolError InvalidCredentials = new(401, "invalid_credentials", "The sign-in details are not correct.");
    private static readonly PoolError InvalidToken = new(400, "invalid_token", "The token is wrong, expired or already used.");
    private static readonly PoolError EmailNotVerified = new(403, "email_not_verified", "Verify the email of this account before signing in.");

    public async ValueTask<PoolResult<PoolSignUpResponse>> SignUpAsync(PoolContext pool, PoolSignUpRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var startedAt = Now();
        var loaded = await LoadAsync(pool, cancellationToken);
        if (loaded is not PoolState state)
        {
            return Fail(loaded);
        }

        if (!state.Settings.SignUpEnabled)
        {
            return new PoolError(403, "sign_up_disabled", "Sign-up is turned off for this user pool.");
        }

        var client = Clean(request.Client);
        if (LimitAddress(pool, client) is { } limited)
        {
            return limited;
        }

        var prepared = await PrepareUserAsync(state, request.Email, request.Username, request.Name, request.Metadata, request.Password, passwordRequired: true, cancellationToken);
        if (prepared is not Dictionary<string, object?> data)
        {
            return Fail(prepared);
        }

        var id = NewId();
        var writes = new PoolWrites().Create(PoolSchema.Users, id, data);
        Record(writes, "user.signed_up", id, client: client);
        var email = (string?)data["email"];
        var verification = email is null ? null : Issue(writes, VerifyEmailKind, id, email, VerifyEmailLifetime);
        var committed = await _storage.CommitAsync(pool.Key, writes);
        if (committed is not PoolDone)
        {
            return committed is PoolError { Code: PoolStorage.DuplicateCode } ? await TakenAsync(pool, data, null, cancellationToken) : Fail(committed);
        }

        if (state.Settings.RequireVerifiedEmail && email is not null)
        {
            return await GetUserAsync(pool, id, cancellationToken) switch
            {
                PoolUser user => new PoolSignUpResponse(user, verification, null),
                PoolError error => error,
            };
        }

        return await IssueAsync(state, id, startedAt, ["pwd"], client, created: true, Ready, cancellationToken) switch
        {
            PoolSignInResponse signedIn => new PoolSignUpResponse(signedIn.User!, verification, signedIn.Session),
            PoolError error => error,
        };
    }

    public async ValueTask<PoolResult<PoolSignInResponse>> SignInAsync(PoolContext pool, PoolSignInRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var startedAt = Now();
        var loaded = await LoadAsync(pool, cancellationToken);
        if (loaded is not PoolState state)
        {
            return Fail(loaded);
        }

        var client = Clean(request.Client);
        if (LimitAddress(pool, client) is { } limited)
        {
            return limited;
        }

        var password = request.Password ?? string.Empty;
        if (password.Length > PoolPasswords.MaxImportedLength)
        {
            return PoolPasswords.TooLong;
        }

        var (field, identifier) = Identify(request.Identifier);
        using var turn = await _gates.AcquireAsync($"sign-in:{pool.Key}:{identifier}", cancellationToken);
        var found = await _storage.FindAsync(pool.Key, PoolSchema.Users, cancellationToken, (field, identifier));
        if (found is PoolError unread)
        {
            return unread;
        }

        var user = found is StoredDocument document ? document : null;
        var keys = FailureKeys("sign-in", identifier, client);
        if (await SignsInFromAsync(pool, user?.Id ?? "-", client, cancellationToken))
        {
            keys = keys[1..];
        }

        if (await LockedAsync(pool, keys, cancellationToken) is { } locked)
        {
            return locked;
        }

        var stored = user?.Text("password_hash");
        var verified = await passwords.VerifyAsync(state.Pool.ProjectId, stored, password, state.Legacy, cancellationToken);
        if (verified is not bool matched)
        {
            return Fail(verified);
        }

        if (!matched || user is null || user.Number("disabled_at") is not null)
        {
            return await FailAsync(pool, keys, "sign_in.failed", user?.Id, client, InvalidCredentials, cancellationToken);
        }

        if (state.Settings.RequireVerifiedEmail && user.Text("email") is not null && !user.Flag("email_verified"))
        {
            return EmailNotVerified;
        }

        string? upgraded = null;
        if (user.Flag("password_legacy") && await passwords.HashAsync(state.Pool.ProjectId, password, cancellationToken) is string rehashed)
        {
            upgraded = rehashed;
        }

        if (user.Text("mfa_secret") is not null)
        {
            return await ChallengeAsync(pool, user, startedAt, ["pwd"], client, upgraded, keys, cancellationToken);
        }

        return await IssueAsync(state, user.Id, startedAt, ["pwd"], client, created: false, (current, writes, changes) =>
        {
            if (current.Text("password_hash") != stored || current.Text("mfa_secret") is not null)
            {
                return ValueTask.FromResult<PoolError?>(InvalidCredentials);
            }

            Upgrade(changes, upgraded);
            Forgive(writes, keys);
            return ValueTask.FromResult<PoolError?>(null);
        }, cancellationToken);
    }

    public async ValueTask<PoolResult<PoolDeliveryResponse>> StartMailAsync(
        PoolContext pool, PoolIdentifierRequest request, bool reset, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (LimitAddress(pool, Clean(request.Client)) is { } limited)
        {
            return limited;
        }

        var loaded = await LoadAsync(pool, cancellationToken);
        if (loaded is not PoolState)
        {
            return Fail(loaded);
        }

        var (field, identifier) = Identify(request.Identifier);
        var kind = reset ? ResetPasswordKind : VerifyEmailKind;
        var throttled = MailLimited(pool, kind, identifier, Clean(request.Client));
        var found = await _storage.FindAsync(pool.Key, PoolSchema.Users, cancellationToken, (field, identifier));
        if (found is PoolError unread)
        {
            return unread;
        }

        var user = found is StoredDocument document ? document : null;
        var email = user is null ? null : reset ? user.Text("email") : AwaitedEmail(user);
        var eligible = user is not null && email is not null && !throttled && user.Number("disabled_at") is null;
        var writes = new PoolWrites();
        var lifetime = reset ? ResetPasswordLifetime : VerifyEmailLifetime;
        var delivery = Issue(writes, eligible ? kind : DecoyKind, eligible ? user!.Id : "-", eligible ? email! : "-", eligible ? lifetime : TimeSpan.FromMinutes(1));
        Record(writes, user is null ? UnknownUserEvent : reset ? "password.reset_requested" : "email.verification_requested", user?.Id, detail: eligible ? null : "not_sent");
        return await _storage.CommitAsync(pool.Key, writes) switch
        {
            PoolDone => new PoolDeliveryResponse(eligible ? delivery : null),
            PoolError error => error,
        };
    }

    public async ValueTask<PoolResult<PoolUser>> ResetPasswordAsync(PoolContext pool, PoolResetPasswordRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var loaded = await LoadAsync(pool, cancellationToken);
        if (loaded is not PoolState state)
        {
            return Fail(loaded);
        }

        var opened = await OpenMailAsync(pool, ResetPasswordKind, request.Token, cancellationToken);
        if (opened is not PoolMail first)
        {
            return Fail(opened);
        }

        if (PoolPasswords.Problem(request.NewPassword, state.Settings.MinPasswordLength, first.User.Text("email"), first.User.Text("username")) is { } problem)
        {
            return new PoolError(400, "weak_password", problem);
        }

        var hashed = await passwords.HashAsync(state.Pool.ProjectId, request.NewPassword, cancellationToken);
        if (hashed is not string hash)
        {
            return Fail(hashed);
        }

        return await RetryAsync<PoolUser>(async () =>
        {
            var again = await OpenMailAsync(pool, ResetPasswordKind, request.Token, cancellationToken);
            if (again is not PoolMail mail)
            {
                return Fail(again);
            }

            var writes = new PoolWrites().Delete(PoolSchema.Tokens, mail.Token);
            if ((await RevokeSessionsAsync(pool, writes, mail.User.Id, "password_reset", null, cancellationToken)
                ?? await DropTokensAsync(pool, writes, mail.User, cancellationToken, mail.Token.Id)) is { } unread)
            {
                return unread;
            }

            var changes = new Dictionary<string, object?>(StringComparer.Ordinal) { ["password_hash"] = hash, ["password_legacy"] = false, ["email_verified"] = true, ["email_pending"] = null };
            if (!mail.User.Flag("email_verified") && await DropFactorsAsync(pool, writes, changes, mail.User.Id, cancellationToken) is { } unreadFactors)
            {
                return unreadFactors;
            }

            writes.Update(PoolSchema.Users, mail.User, changes);
            var client = Clean(request.Client);
            Forgive(writes, [.. FailureKeys("sign-in", mail.User.Text("email") ?? "-", client), .. FailureKeys("sign-in", mail.User.Text("username") ?? "@", client)]);
            Record(writes, "password.reset", mail.User.Id);
            return await CommitAsync(pool, writes, cancellationToken) switch
            {
                PoolDone => await GetUserAsync(pool, mail.User.Id, cancellationToken),
                PoolError error => error,
            };
        });
    }

    public async ValueTask<PoolResult<PoolSignInResponse>> ChangePasswordAsync(PoolContext pool, PoolChangePasswordRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var startedAt = Now();
        var loaded = await LoadAsync(pool, cancellationToken);
        if (loaded is not PoolState state)
        {
            return Fail(loaded);
        }

        var outcome = await AccessAsync(state, request.AccessToken, fresh: false, cancellationToken);
        if (outcome is not PoolAccess access)
        {
            return Fail(outcome);
        }

        if (request.CurrentPassword is { Length: > PoolPasswords.MaxImportedLength })
        {
            return PoolPasswords.TooLong;
        }

        var user = access.User;
        var stored = user.Text("password_hash");
        if (stored is null)
        {
            if (await AccessAsync(state, request.AccessToken, fresh: true, cancellationToken) is PoolError stale)
            {
                return stale;
            }
        }
        else
        {
            var keys = FailureKeys("password", user.Id, null);
            using var turn = await _gates.AcquireAsync($"password:{pool.Key}:{user.Id}", cancellationToken);
            if (await LockedAsync(pool, keys, cancellationToken) is { } locked)
            {
                return locked;
            }

            var verified = await passwords.VerifyAsync(state.Pool.ProjectId, stored, request.CurrentPassword ?? string.Empty, default, cancellationToken);
            if (verified is not bool matched)
            {
                return Fail(verified);
            }

            if (!matched)
            {
                return await FailAsync(pool, keys, "password.change_failed", user.Id, null, new PoolError(403, "wrong_password", "The current password is not correct."), cancellationToken);
            }
        }

        if (PoolPasswords.Problem(request.NewPassword, state.Settings.MinPasswordLength, user.Text("email"), user.Text("username")) is { } problem)
        {
            return new PoolError(400, "weak_password", problem);
        }

        var hashed = await passwords.HashAsync(state.Pool.ProjectId, request.NewPassword, cancellationToken);
        if (hashed is not string hash)
        {
            return Fail(hashed);
        }

        var methods = access.Session.Read<string[]>("methods") ?? ["pwd"];
        return await IssueAsync(state, user.Id, startedAt, methods, access.Session.Read<PoolClient>("client"), created: false, access.Session.Number("auth_at"), async (current, writes, changes) =>
        {
            if (current.Text("password_hash") != stored)
            {
                return InvalidSession;
            }

            changes["password_hash"] = hash;
            changes["password_legacy"] = false;
            changes["email_pending"] = null;
            Record(writes, "password.changed", user.Id, access.Session.Id);
            var unread = await RevokeSessionsAsync(pool, writes, user.Id, "password_changed", null, cancellationToken)
                ?? await DropTokensAsync(pool, writes, current, cancellationToken);
            return unread ?? (writes.Revoked.Exists(revoked => revoked.SessionId == access.Session.Id) ? null : InvalidSession);
        }, cancellationToken);
    }

    private readonly record struct PoolMail(StoredDocument Token, StoredDocument User);

    private readonly union PoolMailOutcome(PoolMail, PoolError);

    private async ValueTask<PoolMailOutcome> OpenMailAsync(PoolContext pool, string kind, string? value, CancellationToken cancellationToken)
    {
        var opened = await OpenTokenAsync(pool, kind, value, cancellationToken);
        if (opened is not StoredDocument token)
        {
            return Fail(opened, InvalidToken);
        }

        var found = await _storage.GetAsync(pool.Key, PoolSchema.Users, token.Text("subject") ?? string.Empty, cancellationToken);
        return found is StoredDocument user && user.Number("disabled_at") is null
            && token.Read<Dictionary<string, string>>("data")?.GetValueOrDefault("email") is { } email
            && email == (kind == VerifyEmailKind ? AwaitedEmail(user) : user.Text("email"))
                ? new PoolMail(token, user)
                : found is PoolError error ? error : InvalidToken;
    }

    private async ValueTask<PoolFound> OpenTokenAsync(PoolContext pool, string kind, string? value, CancellationToken cancellationToken) =>
        value is not { Length: >= 40 and <= 200 }
            ? new PoolMissing()
            : await _storage.GetAsync(pool.Key, PoolSchema.Tokens, crypto.HashToken(value), cancellationToken) switch
            {
                StoredDocument token when token.Text("kind") == kind && token.Number("expires_at") > Now() => token,
                StoredDocument or PoolMissing => new PoolMissing(),
                PoolError error => error,
            };

    private string AddToken(PoolWrites writes, string kind, string subject, object data, TimeSpan lifetime)
    {
        var token = NewToken();
        StoreToken(writes, token, kind, subject, data, lifetime);
        return token;
    }

    private string NewToken() => crypto.GenerateSecretToken("tsut");

    private void StoreToken(PoolWrites writes, string token, string kind, string subject, object data, TimeSpan lifetime) =>
        writes.Create(PoolSchema.Tokens, crypto.HashToken(token), new()
        {
            ["kind"] = kind,
            ["subject"] = subject,
            ["data"] = data,
            ["attempts"] = 0,
            ["expires_at"] = Now() + (long)lifetime.TotalMilliseconds,
        });

    private PoolDelivery Issue(PoolWrites writes, string kind, string userId, string email, TimeSpan lifetime)
    {
        var token = AddToken(writes, kind, userId, new Dictionary<string, string>(StringComparer.Ordinal) { ["email"] = email }, lifetime);
        return new PoolDelivery(email, userId, token, time.GetUtcNow() + lifetime);
    }

    private async ValueTask<PoolError?> DropTokensAsync(PoolContext pool, PoolWrites writes, StoredDocument user, CancellationToken cancellationToken, params string[] except)
    {
        void Drop(StoredDocument token)
        {
            if (!except.Contains(token.Id) && token.Number("expires_at") > Now())
            {
                writes.Clear(PoolSchema.Tokens, token.Id);
            }
        }

        return await ForEachOfAsync(pool, PoolSchema.Tokens, "subject", user.Id, Drop, cancellationToken)
            ?? (user.Text("email") is { } email ? await ForEachOfAsync(pool, PoolSchema.Tokens, "subject", SignUpSubject(email), Drop, cancellationToken) : null);
    }

    private async ValueTask<PoolError?> DropFactorsAsync(
        PoolContext pool, PoolWrites writes, Dictionary<string, object?> changes, string userId, CancellationToken cancellationToken)
    {
        foreach (var field in new[] { "mfa_secret", "mfa_pending", "mfa_step", "mfa_recovery" })
        {
            changes[field] = null;
        }

        Record(writes, FactorsRemovedEvent, userId);
        return await ForEachOfAsync(pool, PoolSchema.Passkeys, "user_id", userId, passkey => writes.Clear(PoolSchema.Passkeys, passkey.Id), cancellationToken)
            ?? await ForEachOfAsync(pool, PoolSchema.Identities, "user_id", userId, identity => writes.Clear(PoolSchema.Identities, identity.Id), cancellationToken);
    }

    private async ValueTask<PoolError?> ForEachOfAsync(
        PoolContext pool, string collection, string field, string value, Action<StoredDocument> visit, CancellationToken cancellationToken)
    {
        string? cursor = null;
        do
        {
            var found = await _storage.QueryAsync(
                pool.Key, collection, new QueryRequest(PoolStorage.Eq(field, value), [new SortSpec("id")], Limit: 500, Cursor: cursor, IncludeTotal: false), cancellationToken);
            if (found is not QueryResponse page)
            {
                return Fail(found);
            }

            foreach (var item in page.Items)
            {
                visit(item);
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null);

        return null;
    }

    private ValueTask<PoolResult<PoolSignInResponse>> ChallengeAsync(
        PoolContext pool, StoredDocument verified, long startedAt, string[] methods, PoolClient? client, string? upgraded, string[] keys, CancellationToken cancellationToken)
    {
        if (LimitCeremonies(pool, "challenge", verified.Id) is { } limited)
        {
            return ValueTask.FromResult<PoolResult<PoolSignInResponse>>(limited);
        }

        return RetryAsync<PoolSignInResponse>(async () =>
        {
            var found = await _storage.GetAsync(pool.Key, PoolSchema.Users, verified.Id, cancellationToken);
            if (found is not StoredDocument user)
            {
                return Fail(found, InvalidCredentials);
            }

            if (user.Number("disabled_at") is not null || user.Number("sessions_ended_at") > startedAt || user.Text("mfa_secret") is null || user.Text("password_hash") != verified.Text("password_hash"))
            {
                return InvalidCredentials;
            }

            var changes = new Dictionary<string, object?>(StringComparer.Ordinal) { ["password_legacy"] = user.Flag("password_legacy") };
            Upgrade(changes, upgraded);
            var writes = new PoolWrites().Update(PoolSchema.Users, user, changes);
            var token = AddToken(writes, MfaKind, user.Id, new Dictionary<string, object?>(StringComparer.Ordinal) { ["methods"] = methods }, MfaLifetime);
            Forgive(writes, keys);
            Record(writes, "sign_in.second_factor_required", user.Id, client: client);
            return await _storage.CommitAsync(pool.Key, writes) switch
            {
                PoolDone => new PoolSignInResponse(
                    PoolSignInResponse.MfaRequired, Challenge: new PoolMfaChallenge(token, time.GetUtcNow() + MfaLifetime, ["totp", "recovery_code"])),
                PoolError error => error,
            };
        });
    }

    private static void Upgrade(Dictionary<string, object?> changes, string? hash)
    {
        if (hash is not null)
        {
            changes["password_hash"] = hash;
            changes["password_legacy"] = false;
        }
    }

    private static ValueTask<PoolError?> Ready(StoredDocument user, PoolWrites writes, Dictionary<string, object?> changes) => ValueTask.FromResult<PoolError?>(null);

    private static (string Field, string Value) Identify(string? identifier) =>
        identifier?.Contains('@', StringComparison.Ordinal) == true
            ? ("email", PoolRules.Email(identifier) ?? "-")
            : ("username", PoolRules.Username(identifier) ?? "@");

    private PoolError? LimitAddress(PoolContext pool, PoolClient? client) =>
        Network(client) is { } network && _limiter.Refuse(pool.Key, $"address:{network}", SignInsPerAddress, TimeSpan.FromMinutes(1)) is { } wait
            ? new PoolError(429, "rate_limited", "Too many attempts from this address. Try again later.", wait)
            : null;

    private bool MailLimited(PoolContext pool, string kind, string identifier, PoolClient? client) =>
        _limiter.Refuse(pool.Key, $"mail:{kind}:{identifier}:{Network(client)}", MailsPerClient, FailureWindow) is not null
        || _limiter.Refuse(pool.Key, $"mail:{kind}:{identifier}", MailsPerIdentifier, FailureWindow) is not null;

    private string[] FailureKeys(string purpose, string identifier, PoolClient? client) =>
        Network(client) is { } network
            ? [crypto.HashToken($"{purpose}:{identifier}"), crypto.HashToken($"{purpose}:{identifier}:{network}")]
            : [crypto.HashToken($"{purpose}:{identifier}")];

    private async ValueTask<PoolError?> LockedAsync(PoolContext pool, string[] keys, CancellationToken cancellationToken)
    {
        foreach (var key in keys)
        {
            switch (await _storage.GetAsync(pool.Key, PoolSchema.Failures, key, cancellationToken))
            {
                case StoredDocument failure when failure.Number("locked_until") is { } until && until > Now():
                    return new PoolError(429, "sign_in_locked", "Too many failed attempts. Try again later.", TimeSpan.FromMilliseconds(until - Now()));
                case PoolError error:
                    return error;
                case StoredDocument or PoolMissing:
                    break;
            }
        }

        return null;
    }

    private async ValueTask<PoolError> FailAsync(
        PoolContext pool, string[] keys, string type, string? userId, PoolClient? client, PoolError answer, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var now = Now();
            var writes = new PoolWrites();
            for (var i = 0; i < keys.Length; i++)
            {
                var found = await _storage.GetAsync(pool.Key, PoolSchema.Failures, keys[i], cancellationToken);
                if (found is PoolError unread)
                {
                    return unread;
                }

                var existing = found is StoredDocument document ? document : null;
                var recent = existing is not null && existing.Number("since") > now - (long)FailureWindow.TotalMilliseconds && existing.Number("locked_until") is null or 0;
                var count = recent ? (existing!.Number("count") ?? 0) + 1 : 1;
                var limit = i == 0 && keys.Length > 1 ? FailuresPerIdentifier : FailuresPerClient;
                var data = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["count"] = count,
                    ["since"] = recent ? existing!.Number("since") : now,
                    ["locked_until"] = count >= limit ? now + (long)FailureWindow.TotalMilliseconds : 0,
                };
                _ = existing is null ? writes.Create(PoolSchema.Failures, keys[i], data) : writes.Update(PoolSchema.Failures, existing, data);
            }

            Record(writes, userId is null ? UnknownUserEvent : type, userId, client: client);
            switch (await _storage.CommitAsync(pool.Key, writes))
            {
                case PoolDone:
                    return answer;
                case PoolError { Code: PoolStorage.ConflictCode or PoolStorage.DuplicateCode }:
                    break;
                case PoolError error:
                    return error;
            }
        }

        return PoolStorage.Conflict;
    }

    private static void Forgive(PoolWrites writes, string[] keys)
    {
        foreach (var key in keys)
        {
            writes.Clear(PoolSchema.Failures, key);
        }
    }

    private static PoolError Fail(PoolAccessOutcome outcome) => outcome is PoolError error ? error : InvalidSession;

    private static PoolError Fail(PoolMailOutcome outcome) => outcome is PoolError error ? error : InvalidToken;
}
