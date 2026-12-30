using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.UserPools;

public sealed partial class UserPools
{
    public const int MaxPage = 100;

    private static readonly PoolError UserMissing = new(404, "user_not_found", "This user pool has no user with this ID.");
    private static readonly PoolError EmailTaken = new(409, "email_taken", "Another user of this pool has this email.");
    private static readonly PoolError EmailChangePending = new(
        409, "email_change_pending", "This user has a pending email. Send email together with emailVerified, so that it is clear which address was verified.");

    private static readonly PoolError UsernameTaken = new(409, "username_taken", "Another user of this pool has this username.");
    private static readonly PoolError IdTaken = new(409, "user_id_taken", "Another user of this pool has this ID.");

    public async ValueTask<PoolResult<PoolUserList>> ListUsersAsync(
        PoolContext pool, int limit, string? cursor, string? email, string? username, string? tenantId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pool);
        if (limit is < 1 or > MaxPage)
        {
            return Invalid($"limit must be from 1 to {MaxPage}.");
        }

        if (tenantId is not null)
        {
            return await ListTenantUsersAsync(pool, limit, cursor, tenantId, cancellationToken);
        }

        var where = (email, username) switch
        {
            ({ } value, _) => PoolStorage.Eq("email", PoolRules.Email(value) ?? "-"),
            (null, { } value) => PoolStorage.Eq("username", PoolRules.Username(value) ?? "@"),
            (null, null) => null,
        };
        return await _storage.QueryAsync(
            pool.Key, PoolSchema.Users, new QueryRequest(where, [new SortSpec("id")], Limit: limit, Cursor: cursor, IncludeTotal: false), cancellationToken) switch
        {
            QueryResponse page => new PoolUserList([.. page.Items.Select(ToUser)], page.NextCursor),
            PoolError error => error,
        };
    }

    public async ValueTask<PoolResult<PoolUser>> GetUserAsync(PoolContext pool, string userId, CancellationToken cancellationToken) =>
        await _storage.GetAsync(pool.Key, PoolSchema.Users, userId, cancellationToken) switch
        {
            StoredDocument user => ToUser(user),
            PoolMissing => UserMissing,
            PoolError error => error,
        };

    public async ValueTask<PoolResult<PoolUser>> CreateUserAsync(PoolContext pool, CreatePoolUserRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var loaded = await LoadAsync(pool, cancellationToken);
        if (loaded is not PoolState state)
        {
            return Fail(loaded);
        }

        if (request.Id is not null && !PoolRules.IsUserId(request.Id))
        {
            return Invalid(Identifiers.InvalidDocumentIdMessage);
        }

        var prepared = await PrepareUserAsync(state, request.Email, request.Username, request.Name, request.Metadata, request.Password, passwordRequired: false, cancellationToken);
        if (prepared is not Dictionary<string, object?> data)
        {
            return Fail(prepared);
        }

        data["email_verified"] = request.EmailVerified && data["email"] is not null;
        var id = request.Id ?? NewId();
        var writes = new PoolWrites().Create(PoolSchema.Users, id, data);
        Record(writes, "user.created", id);
        return await _storage.CommitAsync(pool.Key, writes) switch
        {
            PoolDone => await GetUserAsync(pool, id, cancellationToken),
            PoolError { Code: PoolStorage.DuplicateCode } => await TakenAsync(pool, data, null, cancellationToken),
            PoolError error => error,
        };
    }

    public ValueTask<PoolResult<PoolUser>> UpdateUserAsync(PoolContext pool, string userId, UpdatePoolUserRequest request, CancellationToken cancellationToken) =>
        RetryAsync<PoolUser>(async () =>
        {
            ArgumentNullException.ThrowIfNull(request);
            var loaded = await LoadAsync(pool, cancellationToken);
            if (loaded is not PoolState state)
            {
                return Fail(loaded);
            }

            var found = await _storage.GetAsync(pool.Key, PoolSchema.Users, userId, cancellationToken);
            if (found is not StoredDocument user)
            {
                return Fail(found, UserMissing);
            }

            var data = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (request.Email is { } newEmail)
            {
                var email = PoolRules.Email(newEmail);
                if (newEmail.Length > 0 && email is null)
                {
                    return Invalid("email is not a valid email address.");
                }

                var current = user.Text("email");
                var pending = false;
                if (email is not null && email != current)
                {
                    switch (await _storage.FindAsync(pool.Key, PoolSchema.Users, cancellationToken, ("email", email)))
                    {
                        case StoredDocument:
                            return EmailTaken;
                        case PoolError error:
                            return error;
                        case PoolMissing:
                            break;
                    }

                    if (request.EmailVerified is not true)
                    {
                        var used = await HasMethodsAsync(pool, user, cancellationToken);
                        if (used is not bool inUse)
                        {
                            return Fail(used);
                        }

                        pending = inUse;
                    }
                }

                data["email_pending"] = pending ? email : null;
                if (!pending)
                {
                    data["email"] = email;
                    if (email != current)
                    {
                        data["email_verified"] = false;
                    }
                }
            }

            if (request.Username is { } newUsername)
            {
                var username = PoolRules.Username(newUsername);
                if (newUsername.Length > 0 && username is null)
                {
                    return Invalid("username has 1 to 128 characters without spaces or @.");
                }

                data["username"] = username;
            }

            if (!PoolRules.IsName(request.Name) || !PoolRules.IsMetadata(request.Metadata))
            {
                return Invalid("name has at most 200 characters and metadata is an object of at most 16 KiB.");
            }

            if (request.Name is not null)
            {
                data["name"] = request.Name.Length == 0 ? null : request.Name;
            }

            if (request.Metadata is { } metadata)
            {
                data["metadata"] = metadata;
            }

            var emailAfter = data.TryGetValue("email", out var changed) ? (string?)changed : user.Text("email");
            var usernameAfter = data.TryGetValue("username", out var renamed) ? (string?)renamed : user.Text("username");
            if (emailAfter is null && usernameAfter is null)
            {
                return Invalid("A user needs an email or a username.");
            }

            if (request.EmailVerified is true && request.Email is null && user.Text("email_pending") is not null)
            {
                return EmailChangePending;
            }

            if (request.EmailVerified is { } verified && data.GetValueOrDefault("email_pending") is null)
            {
                data["email_verified"] = verified && emailAfter is not null;
            }

            var writes = new PoolWrites();
            if (request.Password is { } password)
            {
                if (PoolPasswords.Problem(password, state.Settings.MinPasswordLength, emailAfter, usernameAfter) is { } problem)
                {
                    return new PoolError(400, "weak_password", problem);
                }

                var hashed = await passwords.HashAsync(state.Pool.ProjectId, password, cancellationToken);
                if (hashed is not string hash)
                {
                    return Fail(hashed);
                }

                data["password_hash"] = hash;
                data["password_legacy"] = false;
                data.TryAdd("email_pending", null);
                if (await RevokeSessionsAsync(pool, writes, userId, "password_changed", null, cancellationToken) is { } unread)
                {
                    return unread;
                }
            }

            if (data.Count == 0)
            {
                return ToUser(user);
            }

            if (request.Password is not null || emailAfter != user.Text("email"))
            {
                if (await DropTokensAsync(pool, writes, user, cancellationToken) is { } unread)
                {
                    return unread;
                }
            }

            writes.Update(PoolSchema.Users, user, data);
            Record(writes, "user.updated", userId, detail: string.Join(',', data.Keys.Where(static key => key != "password_legacy").Order(StringComparer.Ordinal)));
            return await CommitAsync(pool, writes, cancellationToken) switch
            {
                PoolDone => await GetUserAsync(pool, userId, cancellationToken),
                PoolError { Code: PoolStorage.DuplicateCode } => await TakenAsync(pool, data, userId, cancellationToken),
                PoolError error => error,
            };
        });

    public ValueTask<PoolResult<PoolUser>> SetDisabledAsync(PoolContext pool, string userId, bool disabled, CancellationToken cancellationToken) =>
        RetryAsync<PoolUser>(async () =>
        {
            var found = await _storage.GetAsync(pool.Key, PoolSchema.Users, userId, cancellationToken);
            if (found is not StoredDocument user)
            {
                return Fail(found, UserMissing);
            }

            if (user.Number("disabled_at") is not null == disabled)
            {
                return ToUser(user);
            }

            var writes = new PoolWrites().Update(PoolSchema.Users, user, disabled
                ? new() { ["disabled_at"] = Now(), ["sessions_ended_at"] = Now(), ["email_pending"] = null }
                : new() { ["disabled_at"] = null });
            if (disabled && (await RevokeSessionsAsync(pool, writes, userId, "user_disabled", null, cancellationToken)
                ?? await DropTokensAsync(pool, writes, user, cancellationToken)) is { } unread)
            {
                return unread;
            }

            Record(writes, disabled ? "user.disabled" : "user.enabled", userId);
            return await CommitAsync(pool, writes, cancellationToken) switch
            {
                PoolDone => await GetUserAsync(pool, userId, cancellationToken),
                PoolError error => error,
            };
        });

    public ValueTask<PoolResult<PoolUserDeleted>> DeleteUserAsync(PoolContext pool, string userId, CancellationToken cancellationToken) =>
        RetryAsync<PoolUserDeleted>(async () =>
        {
            var found = await _storage.GetAsync(pool.Key, PoolSchema.Users, userId, cancellationToken);
            if (found is not StoredDocument user)
            {
                return Fail(found, UserMissing);
            }

            if (await ForgetAddressesAsync(pool, userId, cancellationToken) is { } kept)
            {
                return kept;
            }

            var writes = new PoolWrites();
            if ((await RevokeSessionsAsync(pool, writes, userId, "user_deleted", null, cancellationToken)
                ?? await DropTokensAsync(pool, writes, user, cancellationToken)) is { } unread)
            {
                return unread;
            }

            writes.Delete(PoolSchema.Users, user);
            Record(writes, "user.deleted", userId);
            return await CommitAsync(pool, writes, cancellationToken) switch
            {
                PoolDone => new PoolUserDeleted(userId, true),
                PoolError error => error,
            };
        });

    public async ValueTask<PoolResult<PoolTenantLinkList>> ListTenantLinksAsync(PoolContext pool, string userId, CancellationToken cancellationToken)
    {
        var found = await _storage.GetAsync(pool.Key, PoolSchema.Users, userId, cancellationToken);
        if (found is not StoredDocument)
        {
            return Fail(found, UserMissing);
        }

        return await _storage.QueryAsync(
            pool.Key, PoolSchema.Tenants, new QueryRequest(PoolStorage.Eq("user_id", userId), [new SortSpec("tenant_id")], Limit: 1000, IncludeTotal: false), cancellationToken) switch
        {
            QueryResponse page => new PoolTenantLinkList([.. page.Items.Select(static link =>
                new PoolTenantLink(link.Text("tenant_id") ?? string.Empty, link.Text("role"), link.Time("linked_at") ?? link.CreatedAt))]),
            PoolError error => error,
        };
    }

    public ValueTask<PoolResult<PoolTenantLink>> LinkTenantAsync(PoolContext pool, string userId, string tenantId, string? role, CancellationToken cancellationToken) =>
        RetryAsync<PoolTenantLink>(async () =>
        {
            if (role is { Length: 0 or > 64 } || role?.Any(char.IsControl) == true)
            {
                return Invalid("role has 1 to 64 characters.");
            }

            var found = await _storage.GetAsync(pool.Key, PoolSchema.Users, userId, cancellationToken);
            if (found is not StoredDocument)
            {
                return Fail(found, UserMissing);
            }

            var link = await _storage.FindAsync(pool.Key, PoolSchema.Tenants, cancellationToken, ("user_id", userId), ("tenant_id", tenantId));
            var writes = new PoolWrites();
            var at = Now();
            switch (link)
            {
                case PoolError error:
                    return error;
                case StoredDocument existing:
                    at = existing.Number("linked_at") ?? at;
                    writes.Update(PoolSchema.Tenants, existing, new() { ["role"] = role });
                    break;
                case PoolMissing:
                    writes.Create(PoolSchema.Tenants, null, new() { ["user_id"] = userId, ["tenant_id"] = tenantId, ["role"] = role, ["linked_at"] = at });
                    break;
            }

            Record(writes, "user.tenant_linked", userId, detail: tenantId);
            return await _storage.CommitAsync(pool.Key, writes) switch
            {
                PoolDone => new PoolTenantLink(tenantId, role, DateTimeOffset.FromUnixTimeMilliseconds(at)),
                PoolError { Code: PoolStorage.DuplicateCode } => PoolStorage.Conflict,
                PoolError error => error,
            };
        });

    public ValueTask<PoolResult<PoolDone>> UnlinkTenantAsync(PoolContext pool, string userId, string tenantId, CancellationToken cancellationToken) =>
        RetryAsync<PoolDone>(async () =>
        {
            var link = await _storage.FindAsync(pool.Key, PoolSchema.Tenants, cancellationToken, ("user_id", userId), ("tenant_id", tenantId));
            if (link is not StoredDocument existing)
            {
                return Fail(link, new PoolError(404, "tenant_link_not_found", "This user is not linked to this tenant."));
            }

            var writes = new PoolWrites().Delete(PoolSchema.Tenants, existing);
            Record(writes, "user.tenant_unlinked", userId, detail: tenantId);
            return await _storage.CommitAsync(pool.Key, writes);
        });

    private async ValueTask<PoolResult<PoolUserList>> ListTenantUsersAsync(PoolContext pool, int limit, string? cursor, string tenantId, CancellationToken cancellationToken)
    {
        var links = await _storage.QueryAsync(
            pool.Key,
            PoolSchema.Tenants,
            new QueryRequest(PoolStorage.Eq("tenant_id", tenantId), [new SortSpec("user_id")], Limit: limit, Cursor: cursor, IncludeTotal: false),
            cancellationToken);
        if (links is not QueryResponse page)
        {
            return Fail(links);
        }

        var ids = page.Items.Select(static link => link.Text("user_id") ?? string.Empty).ToArray();
        if (ids.Length == 0)
        {
            return new PoolUserList([], null);
        }

        return await _storage.QueryAsync(
            pool.Key, PoolSchema.Users, new QueryRequest(PoolStorage.Compare(FilterOperator.In, "id", ids), [new SortSpec("id")], Limit: limit, IncludeTotal: false), cancellationToken) switch
        {
            QueryResponse users => new PoolUserList([.. users.Items.Select(ToUser)], page.NextCursor),
            PoolError error => error,
        };
    }

    private async ValueTask<PoolResult<Dictionary<string, object?>>> PrepareUserAsync(
        PoolState state, string? email, string? username, string? name, JsonElement? metadata, string? password, bool passwordRequired, CancellationToken cancellationToken)
    {
        var normalizedEmail = PoolRules.Email(email);
        var normalizedUsername = PoolRules.Username(username);
        if (email is { Length: > 0 } && normalizedEmail is null)
        {
            return Invalid("email is not a valid email address.");
        }

        if (username is { Length: > 0 } && normalizedUsername is null)
        {
            return Invalid("username has 1 to 128 characters without spaces or @.");
        }

        if (normalizedEmail is null && normalizedUsername is null)
        {
            return Invalid("A user needs an email or a username.");
        }

        if (!PoolRules.IsName(name) || !PoolRules.IsMetadata(metadata))
        {
            return Invalid("name has at most 200 characters and metadata is an object of at most 16 KiB.");
        }

        string? hash = null;
        if (password is not null || passwordRequired)
        {
            if (PoolPasswords.Problem(password, state.Settings.MinPasswordLength, normalizedEmail, normalizedUsername) is { } problem)
            {
                return new PoolError(400, "weak_password", problem);
            }

            var hashed = await passwords.HashAsync(state.Pool.ProjectId, password!, cancellationToken);
            if (hashed is not string computed)
            {
                return Fail(hashed);
            }

            hash = computed;
        }

        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["email"] = normalizedEmail,
            ["email_verified"] = false,
            ["username"] = normalizedUsername,
            ["name"] = name is { Length: > 0 } ? name : null,
            ["metadata"] = metadata,
            ["password_hash"] = hash,
            ["password_legacy"] = false,
            ["joined_at"] = Now(),
        };
    }

    private async ValueTask<PoolResult<bool>> HasMethodsAsync(PoolContext pool, StoredDocument user, CancellationToken cancellationToken)
    {
        if (user.Flag("email_verified") || user.Text("password_hash") is not null || user.Text("mfa_secret") is not null)
        {
            return true;
        }

        foreach (var collection in new[] { PoolSchema.Passkeys, PoolSchema.Identities })
        {
            switch (await _storage.FindAsync(pool.Key, collection, cancellationToken, ("user_id", user.Id)))
            {
                case StoredDocument:
                    return true;
                case PoolError error:
                    return error;
                case PoolMissing:
                    break;
            }
        }

        return false;
    }

    private async ValueTask<PoolError> TakenAsync(PoolContext pool, Dictionary<string, object?> data, string? self, CancellationToken cancellationToken)
    {
        foreach (var (field, taken) in new[] { ("email", EmailTaken), ("username", UsernameTaken) })
        {
            if (data.GetValueOrDefault(field) is string value)
            {
                switch (await _storage.FindAsync(pool.Key, PoolSchema.Users, cancellationToken, (field, value)))
                {
                    case StoredDocument other when other.Id != self:
                        return taken;
                    case PoolError error:
                        return error;
                    case StoredDocument or PoolMissing:
                        break;
                }
            }
        }

        return self is null ? IdTaken : PoolStorage.Conflict;
    }

    private static PoolUser ToUser(StoredDocument user) => new(
        user.Id,
        user.Text("email"),
        user.Flag("email_verified"),
        user.Text("username"),
        user.Text("name"),
        user.Element("metadata"),
        user.Number("disabled_at") is not null,
        user.Text("password_hash") is not null,
        user.Text("mfa_secret") is not null,
        user.Time("joined_at") ?? user.CreatedAt,
        user.UpdatedAt,
        user.Time("disabled_at"),
        user.Time("last_sign_in_at"),
        user.Text("email_pending"),
        user.Text("mfa_secret") is null ? null : user.Read<string[]>("mfa_recovery")?.Length ?? 0);
}
