using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Server.Features.UserPools;

public sealed partial class UserPools
{
    private static readonly PoolError LastMethod = new(
        409, "last_sign_in_method", "This is the only way this user can sign in. Set a password, add another passkey or an email first.");

    public ValueTask<PoolResult<PoolSessionList>> ListOwnSessionsAsync(PoolContext pool, string accessToken, CancellationToken cancellationToken) =>
        WithAccessAsync<PoolSessionList>(pool, accessToken, fresh: false, (_, access) => ListSessionsAsync(pool, access.User.Id, cancellationToken), cancellationToken);

    public ValueTask<PoolResult<PoolRevoked>> EndOwnSessionAsync(PoolContext pool, PoolEndSessionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return WithAccessAsync<PoolRevoked>(pool, request.AccessToken, fresh: false, async (_, access) =>
            await _storage.GetAsync(pool.Key, PoolSchema.Sessions, request.SessionId ?? string.Empty, cancellationToken) switch
            {
                StoredDocument session when session.Text("user_id") == access.User.Id => await EndAsync(pool, session, "revoked", cancellationToken),
                StoredDocument or PoolMissing => new PoolRevoked(0),
                PoolError error => error,
            }, cancellationToken);
    }

    public ValueTask<PoolResult<PoolRevoked>> SignOutEverywhereAsync(PoolContext pool, PoolSignOutEverywhereRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return WithAccessAsync<PoolRevoked>(pool, request.AccessToken, fresh: false, (_, access) =>
            EndAllAsync(pool, access.User, "signed_out_everywhere", request.KeepCurrent ? access.Session.Id : null, cancellationToken), cancellationToken);
    }

    public ValueTask<PoolResult<PoolUser>> UpdateOwnAccountAsync(PoolContext pool, PoolUpdateAccountRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return WithAccessAsync<PoolUser>(pool, request.AccessToken, fresh: false, async (_, access) =>
        {
            if (request.Name is not { } name || !PoolRules.IsName(name))
            {
                return Invalid("Send a name of at most 200 characters. An empty name removes it.");
            }

            var writes = new PoolWrites().Update(PoolSchema.Users, access.User, new() { ["name"] = name.Length == 0 ? null : name });
            Record(writes, "user.updated", access.User.Id, access.Session.Id, detail: "name");
            return await _storage.CommitAsync(pool.Key, writes) switch
            {
                PoolDone => await GetUserAsync(pool, access.User.Id, cancellationToken),
                PoolError error => error,
            };
        }, cancellationToken);
    }

    public ValueTask<PoolResult<PoolPasskeyList>> ListOwnPasskeysAsync(PoolContext pool, string accessToken, CancellationToken cancellationToken) =>
        WithAccessAsync<PoolPasskeyList>(pool, accessToken, fresh: false, (_, access) => ListPasskeysAsync(pool, access.User.Id, cancellationToken), cancellationToken);

    public ValueTask<PoolResult<PoolDone>> DeleteOwnPasskeyAsync(PoolContext pool, PoolDeletePasskeyRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return WithAccessAsync<PoolDone>(pool, request.AccessToken, fresh: true, async (state, access) =>
        {
            var user = access.User;
            var listed = await PasskeysOfAsync(pool, user.Id, cancellationToken);
            if (listed is not QueryResponse page)
            {
                return Fail(listed);
            }

            if (page.Items.FirstOrDefault(item => item.Id == request.PasskeyId) is not { } passkey)
            {
                return PasskeyMissing;
            }

            if (user.Text("password_hash") is null && user.Text("email") is null)
            {
                switch (await _storage.FindAsync(pool.Key, PoolSchema.Identities, cancellationToken, ("user_id", user.Id)))
                {
                    case PoolMissing:
                        var others = await UsableAsync(state, page.Items.Where(item => item.Id != passkey.Id), cancellationToken);
                        if (others is not true)
                        {
                            return others is PoolError unread ? unread : LastMethod;
                        }

                        break;
                    case PoolError error:
                        return error;
                    case StoredDocument:
                        break;
                }
            }

            var writes = new PoolWrites()
                .Delete(PoolSchema.Passkeys, passkey)
                .Update(PoolSchema.Users, user, new() { ["password_legacy"] = user.Flag("password_legacy") });
            Record(writes, "passkey.removed", user.Id, access.Session.Id);
            return await _storage.CommitAsync(pool.Key, writes);
        }, cancellationToken);
    }

    public ValueTask<PoolResult<PoolAccountExport>> ExportOwnAccountAsync(PoolContext pool, PoolAccountExportRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return WithAccessAsync<PoolAccountExport>(pool, request.AccessToken, fresh: true, async (_, access) =>
        {
            var id = access.User.Id;
            if (request.EventsCursor is null)
            {
                var writes = new PoolWrites();
                Record(writes, "user.data_exported", id, access.Session.Id);
                if (await _storage.CommitAsync(pool.Key, writes) is PoolError unrecorded)
                {
                    return unrecorded;
                }
            }

            var sessions = await ListSessionsAsync(pool, id, cancellationToken);
            if (sessions is not PoolSessionList live)
            {
                return Fail(sessions);
            }

            var passkeys = await ListPasskeysAsync(pool, id, cancellationToken);
            if (passkeys is not PoolPasskeyList keys)
            {
                return Fail(passkeys);
            }

            var links = await ListTenantLinksAsync(pool, id, cancellationToken);
            if (links is not PoolTenantLinkList tenants)
            {
                return Fail(links);
            }

            var identities = await _storage.QueryAsync(
                pool.Key, PoolSchema.Identities, new QueryRequest(PoolStorage.Eq("user_id", id), Limit: 100, IncludeTotal: false), cancellationToken);
            if (identities is not QueryResponse linked)
            {
                return Fail(identities);
            }

            var reclaimed = await _storage.QueryAsync(
                pool.Key,
                PoolSchema.Events,
                new QueryRequest(PoolStorage.All(("user_id", id), ("type", FactorsRemovedEvent)), [new SortSpec("at", SortDirection.Desc)], Limit: 1, IncludeTotal: false),
                cancellationToken);
            if (reclaimed is not QueryResponse reclaims)
            {
                return Fail(reclaimed);
            }

            var ownSince = reclaims.Items is [var last, ..] ? last.Time("at") : null;
            return await EventsAsync(pool, id, MaxPage, request.EventsCursor, cancellationToken) switch
            {
                PoolEventList events => new PoolAccountExport(
                    ToUser(access.User), live.Items, keys.Items,
                    [.. linked.Items.Select(static item => new PoolImportIdentity(item.Text("provider") ?? string.Empty, item.Text("subject") ?? string.Empty))],
                    tenants.Items, [.. events.Items.Select(item => item.SessionId is null || item.At < ownSince ? item with { Ip = null } : item)], events.NextCursor),
                PoolError error => error,
            };
        }, cancellationToken);
    }

    private async ValueTask<PoolResult<bool>> UsableAsync(PoolState state, IEnumerable<StoredDocument> passkeys, CancellationToken cancellationToken)
    {
        foreach (var rpId in passkeys.Select(static item => item.Text("rp_id")).Distinct(StringComparer.Ordinal))
        {
            switch (await PasskeySetupAsync(state, rpId, cancellationToken))
            {
                case PoolPasskeySettings:
                    return true;
                case PoolError { Status: >= 500 } error:
                    return error;
                case PoolError:
                    break;
            }
        }

        return false;
    }
}
