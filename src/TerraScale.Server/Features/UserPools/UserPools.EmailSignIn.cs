using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using TerraScale.Engine.Query;

namespace TerraScale.Server.Features.UserPools;

public sealed partial class UserPools
{
    private const string EmailCodeKind = "email_code";
    private const string EmailLinkKind = "email_link";
    private const string EmailMethod = "email";
    private const string NoUser = "-";

    private static readonly TimeSpan EmailSignInLifetime = TimeSpan.FromMinutes(10);

    private static readonly PoolError EmailSignInOff = new(403, "email_sign_in_disabled", "Turn on emailSignInEnabled in the settings of this user pool first.");

    private sealed record PoolEmailTicket(string Email, string Typed, string? Code, string Other, bool SignUp)
    {
        public override string ToString() => nameof(PoolEmailTicket);
    }

    public async ValueTask<PoolResult<PoolEmailSignInStart>> StartEmailSignInAsync(PoolContext pool, PoolEmailSignInRequest request, CancellationToken cancellationToken)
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

        if (!state.Settings.EmailSignInEnabled)
        {
            return EmailSignInOff;
        }

        if (request.SignUp && !state.Settings.SignUpEnabled)
        {
            return new PoolError(403, "sign_up_disabled", "Sign-up is turned off for this user pool.");
        }

        if (request.SignUp && PoolRules.Email(request.Identifier) is null)
        {
            return Invalid("With signUp, identifier must be a valid email address.");
        }

        var (field, identifier) = Identify(request.Identifier);
        var found = await _storage.FindAsync(pool.Key, PoolSchema.Users, cancellationToken, (field, identifier));
        if (found is PoolError unread)
        {
            return unread;
        }

        var user = found is StoredDocument document ? document : null;
        var email = user is not null ? user.Text("email") : request.SignUp ? identifier : null;
        var throttled = MailLimited(pool, EmailCodeKind, email ?? identifier, Clean(request.Client));
        var sent = !throttled && email is not null && user?.Number("disabled_at") is null;
        var ticket = NewToken();
        var link = NewToken();
        var code = RandomNumberGenerator.GetInt32(0, 100_000_000).ToString("D8", CultureInfo.InvariantCulture);
        var signUp = sent && user is null;
        var subject = signUp ? SignUpSubject(email!) : sent ? user!.Id : NoUser;
        var writes = new PoolWrites();
        StoreToken(writes, ticket, EmailCodeKind, subject,
            new PoolEmailTicket(sent ? email! : identifier, identifier, sent ? HashCode(ticket, code) : null, crypto.HashToken(link), signUp), EmailSignInLifetime);
        StoreToken(writes, link, sent ? EmailLinkKind : DecoyKind, subject,
            new PoolEmailTicket(sent ? email! : identifier, identifier, null, crypto.HashToken(ticket), signUp), EmailSignInLifetime);
        Record(writes, user is null ? UnknownUserEvent : "sign_in.email_requested", user?.Id, client: Clean(request.Client), detail: sent ? null : "not_sent");
        var expires = time.GetUtcNow() + EmailSignInLifetime;
        return await _storage.CommitAsync(pool.Key, writes) switch
        {
            PoolDone => new PoolEmailSignInStart(ticket, expires, sent ? new PoolEmailSignInDelivery(email!, user?.Id, link, code, expires) : null),
            PoolError error => error,
        };
    }

    public async ValueTask<PoolResult<PoolSignInResponse>> FinishEmailSignInAsync(PoolContext pool, PoolEmailSignInFinishRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var startedAt = Now();
        var byLink = request.Token is { Length: > 0 };
        if (byLink == (request.ChallengeToken is { Length: > 0 } && request.Code is { Length: > 0 }))
        {
            return Invalid("Send either token from the link, or challengeToken with code.");
        }

        var client = Clean(request.Client);
        if (LimitAddress(pool, client) is { } limited)
        {
            return limited;
        }

        var loaded = await LoadAsync(pool, cancellationToken);
        if (loaded is not PoolState state)
        {
            return Fail(loaded);
        }

        if (!state.Settings.EmailSignInEnabled)
        {
            return EmailSignInOff;
        }

        var kind = byLink ? EmailLinkKind : EmailCodeKind;
        var value = byLink ? request.Token : request.ChallengeToken;
        var opened = await OpenTokenAsync(pool, kind, value, cancellationToken);
        if (opened is not StoredDocument first || first.Read<PoolEmailTicket>("data") is not { } ticket)
        {
            return Fail(opened, InvalidToken);
        }

        var keys = FailureKeys("email-code", ticket.Typed, client);
        using var turn = await _gates.AcquireAsync($"email-code:{pool.Key}:{ticket.Typed}", cancellationToken);
        if (!byLink && await CheckCodeAsync(pool, request, ticket, keys, client, cancellationToken) is { } refused)
        {
            return refused;
        }

        var resolved = await RetryAsync<PoolResolvedUser>(() => ResolveEmailAsync(state, kind, value!, keys, client, cancellationToken));
        return resolved is PoolResolvedUser match
            ? await SignInResolvedAsync(state, match, EmailMethod, startedAt, client, cancellationToken)
            : Fail(resolved);
    }

    private async ValueTask<PoolError?> CheckCodeAsync(
        PoolContext pool, PoolEmailSignInFinishRequest request, PoolEmailTicket ticket, string[] keys, PoolClient? client, CancellationToken cancellationToken)
    {
        var opened = await OpenTokenAsync(pool, EmailCodeKind, request.ChallengeToken, cancellationToken);
        if (opened is not StoredDocument token)
        {
            return Fail(opened, InvalidToken);
        }

        if (await LockedAsync(pool, keys, cancellationToken) is { } locked)
        {
            return locked;
        }

        var code = new string([.. (request.Code ?? string.Empty).Where(static c => c != '-' && !char.IsWhiteSpace(c))]);
        var given = Encoding.ASCII.GetBytes(HashCode(request.ChallengeToken!, code.Length <= 16 ? code : string.Empty));
        if (CryptographicOperations.FixedTimeEquals(given, Encoding.ASCII.GetBytes(ticket.Code ?? new string('-', given.Length))))
        {
            return null;
        }

        var user = !ticket.SignUp && token.Text("subject") is { } subject and not NoUser ? subject : null;
        return await SpendAttemptAsync(pool, token) ?? await FailAsync(pool, keys, "sign_in.email_code_failed", user, client, WrongCode, cancellationToken);
    }

    private async ValueTask<PoolResult<PoolResolvedUser>> ResolveEmailAsync(
        PoolState state, string kind, string value, string[] keys, PoolClient? client, CancellationToken cancellationToken)
    {
        var pool = state.Pool;
        var opened = await OpenTokenAsync(pool, kind, value, cancellationToken);
        if (opened is not StoredDocument token || token.Read<PoolEmailTicket>("data") is not { } ticket)
        {
            return Fail(opened, InvalidToken);
        }

        var found = ticket.SignUp
            ? await _storage.FindAsync(pool.Key, PoolSchema.Users, cancellationToken, ("email", ticket.Email))
            : await _storage.GetAsync(pool.Key, PoolSchema.Users, token.Text("subject") ?? string.Empty, cancellationToken);
        var writes = new PoolWrites().Delete(PoolSchema.Tokens, token).Clear(PoolSchema.Tokens, ticket.Other);
        Forgive(writes, keys);
        PoolResolvedUser resolved;
        switch (found)
        {
            case PoolError error:
                return error;
            case StoredDocument user when user.Text("email") != ticket.Email || user.Number("disabled_at") is not null:
                return InvalidToken;
            case StoredDocument user:
                resolved = new PoolResolvedUser(user.Id, false);
                var changes = new Dictionary<string, object?>(StringComparer.Ordinal) { ["email_verified"] = true };
                if (!user.Flag("email_verified") && await ReclaimAsync(pool, writes, changes, user, [token.Id, ticket.Other], cancellationToken) is { } unread)
                {
                    return unread;
                }

                writes.Update(PoolSchema.Users, user, changes);
                break;
            case PoolMissing when !ticket.SignUp:
                return InvalidToken;
            case PoolMissing when !state.Settings.SignUpEnabled:
                return new PoolError(403, "sign_up_disabled", "Sign-up is turned off for this user pool.");
            case PoolMissing:
                resolved = new PoolResolvedUser(NewId(), true);
                writes.Create(PoolSchema.Users, resolved.Id, new()
                {
                    ["email"] = ticket.Email,
                    ["email_verified"] = true,
                    ["password_legacy"] = false,
                    ["joined_at"] = Now(),
                });
                Record(writes, "user.signed_up", resolved.Id, client: client, detail: EmailMethod);
                break;
            default:
                return PoolStorage.Conflict;
        }

        return await CommitAsync(pool, writes, cancellationToken) switch
        {
            PoolDone => resolved,
            PoolError { Code: PoolStorage.DuplicateCode } => PoolStorage.Conflict,
            PoolError error => error,
        };
    }

    private async ValueTask<PoolError?> ReclaimAsync(
        PoolContext pool, PoolWrites writes, Dictionary<string, object?> changes, StoredDocument user, string[] kept, CancellationToken cancellationToken)
    {
        changes["password_hash"] = null;
        changes["password_legacy"] = false;
        changes["email_pending"] = null;
        return await RevokeSessionsAsync(pool, writes, user.Id, "email_proven", null, cancellationToken)
            ?? await DropTokensAsync(pool, writes, user, cancellationToken, kept)
            ?? await DropFactorsAsync(pool, writes, changes, user.Id, cancellationToken);
    }

    private string SignUpSubject(string email) => crypto.HashToken("sign-up:" + email);

    private string HashCode(string ticket, string code) => crypto.HashToken($"{ticket}:{code}");
}
