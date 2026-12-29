using System.Net;
using System.Net.Sockets;
using TerraScale.Engine.Query;

namespace TerraScale.Server.Features.UserPools;

public sealed partial class UserPools
{
    private const int CeremoniesPerUser = 30;

    private static readonly TimeSpan CeremonyWindow = TimeSpan.FromMinutes(5);
    private static readonly PoolError AccountProofRequired = new(
        403, "account_proof_required", "Send the access token of a session of this account, or its password. Whoever does not know the password resets it instead.");

    public async ValueTask<PoolResult<PoolUser>> ConfirmEmailAsync(PoolContext pool, PoolVerifyEmailRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Password is { Length: > PoolPasswords.MaxImportedLength })
        {
            return PoolPasswords.TooLong;
        }

        var loaded = await LoadAsync(pool, cancellationToken);
        if (loaded is not PoolState state)
        {
            return Fail(loaded);
        }

        return await RetryAsync<PoolUser>(async () =>
        {
            var opened = await OpenMailAsync(pool, VerifyEmailKind, request.Token, cancellationToken);
            if (opened is not PoolMail mail)
            {
                return Fail(opened);
            }

            if (await ProveAccountAsync(state, mail.User, request.AccessToken, request.Password, cancellationToken) is { } unproven)
            {
                return unproven;
            }

            var writes = new PoolWrites()
                .Delete(PoolSchema.Tokens, mail.Token)
                .Update(PoolSchema.Users, mail.User, new() { ["email"] = AwaitedEmail(mail.User), ["email_verified"] = true, ["email_pending"] = null });
            Record(writes, "email.verified", mail.User.Id);
            return await _storage.CommitAsync(pool.Key, writes) switch
            {
                PoolDone => await GetUserAsync(pool, mail.User.Id, cancellationToken),
                PoolError { Code: PoolStorage.DuplicateCode } => EmailTaken,
                PoolError error => error,
            };
        });
    }

    private static string? AwaitedEmail(StoredDocument user) =>
        user.Text("email_pending") ?? (user.Flag("email_verified") ? null : user.Text("email"));

    private async ValueTask<PoolError?> ProveAccountAsync(PoolState state, StoredDocument user, string? accessToken, string? password, CancellationToken cancellationToken)
    {
        if (accessToken is { Length: > 0 })
        {
            var outcome = await AccessAsync(state, accessToken, fresh: false, cancellationToken);
            if (outcome is PoolAccess access && access.User.Id == user.Id)
            {
                return null;
            }

            if (outcome is PoolError { Status: >= 500 } unread)
            {
                return unread;
            }
        }

        if (password is not { Length: > 0 } || user.Text("password_hash") is not { } stored)
        {
            return AccountProofRequired;
        }

        var pool = state.Pool;
        var keys = FailureKeys("password", user.Id, null);
        using var turn = await _gates.AcquireAsync($"password:{pool.Key}:{user.Id}", cancellationToken);
        if (await LockedAsync(pool, keys, cancellationToken) is { } locked)
        {
            return locked;
        }

        var verified = await passwords.VerifyAsync(pool.ProjectId, stored, password, state.Legacy, cancellationToken);
        if (verified is not bool matched)
        {
            return Fail(verified);
        }

        return matched
            ? null
            : await FailAsync(pool, keys, "email.verification_failed", user.Id, null, new PoolError(403, "wrong_password", "The password is not correct."), cancellationToken);
    }

    private async ValueTask<bool> SignsInFromAsync(PoolContext pool, string userId, PoolClient? client, CancellationToken cancellationToken)
    {
        if (Network(client) is not { } network || await SessionsOfAsync(pool, userId, cancellationToken) is not QueryResponse page)
        {
            return false;
        }

        var now = Now();
        return page.Items.Any(session => IsLive(session, now) && Network(session.Read<PoolClient>("client")) == network);
    }

    private PoolError? LimitCeremonies(PoolContext pool, string kind, string userId) =>
        _limiter.Refuse(pool.Key, $"{kind}:{userId}", CeremoniesPerUser, CeremonyWindow) is { } wait
            ? new PoolError(429, "rate_limited", "This user started this step too often. Try again later.", wait)
            : null;

    private static string? Network(PoolClient? client)
    {
        if (!IPAddress.TryParse(client?.Ip, out var address))
        {
            return null;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            return address.MapToIPv4().ToString();
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return address.ToString();
        }

        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return $"{new IPAddress(bytes)}/64";
    }
}
