using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Auth.Mfa;
using TerraScale.Server.Features.Auth.Passkeys;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.UserPools;

public sealed partial class UserPools
{
    public const int MaxImport = 500;
    private const int ImportChunk = 50;

    private sealed record PoolImportPlan(string Id, Dictionary<string, object?> Data, IReadOnlyList<Dictionary<string, object?>> Passkeys, IReadOnlyList<PoolImportIdentity> Identities);

    private readonly union PoolImportPrepared(PoolImportPlan, PoolError);

    public async ValueTask<PoolResult<PoolImportResponse>> ImportAsync(PoolContext pool, PoolImportRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Users is not { Count: >= 1 and <= MaxImport })
        {
            return Invalid($"users holds from 1 to {MaxImport} users.");
        }

        var loaded = await LoadAsync(pool, cancellationToken);
        if (loaded is not PoolState state)
        {
            return Fail(loaded);
        }

        using var covering = await _gates.AcquireAsync("legacy:" + pool.Key, cancellationToken);
        if (await CoverLegacyWorkAsync(state, request.Users, cancellationToken) is { } uncovered)
        {
            return uncovered;
        }

        var rows = new PoolImportRow[request.Users.Count];
        for (var start = 0; start < rows.Length; start += ImportChunk)
        {
            var count = Math.Min(ImportChunk, rows.Length - start);
            var writes = new PoolWrites();
            var together = new List<(int Index, string Id)>();
            for (var i = start; i < start + count; i++)
            {
                if (request.Users[i] is not { } user)
                {
                    rows[i] = Failed(i, Invalid("A user must be an object."));
                    continue;
                }

                switch (Plan(user))
                {
                    case PoolError error:
                        rows[i] = Failed(i, error);
                        break;
                    case PoolImportPlan plan when await ExistsAsync(pool, plan, cancellationToken):
                        rows[i] = await ImportOneAsync(pool, i, plan, request, cancellationToken);
                        break;
                    case PoolImportPlan plan:
                        AddCreate(writes, plan);
                        together.Add((i, plan.Id));
                        break;
                }
            }

            if (together.Count == 0)
            {
                continue;
            }

            var committed = await _storage.CommitAsync(pool.Key, writes) is PoolDone;
            foreach (var (index, id) in together)
            {
                rows[index] = committed
                    ? new PoolImportRow(index, "created", id)
                    : Plan(request.Users[index]) is PoolImportPlan plan
                        ? await ImportOneAsync(pool, index, plan with { Id = id }, request, cancellationToken)
                        : Failed(index, PoolStorage.Conflict);
            }
        }

        var response = new PoolImportResponse(
            rows.Count(static row => row.Status == "created"),
            rows.Count(static row => row.Status == "updated"),
            rows.Count(static row => row.Status == "unchanged"),
            rows.Count(static row => row.Status == "failed"),
            rows);
        var summary = new PoolWrites();
        Record(summary, "users.imported", detail: $"created {response.Created}, updated {response.Updated}, unchanged {response.Unchanged}, failed {response.Failed}");
        return await _storage.CommitAsync(pool.Key, summary) switch
        {
            PoolDone => response,
            PoolError error => error,
        };
    }

    public async ValueTask<PoolResult<PoolExportResponse>> ExportAsync(PoolContext pool, int limit, string? cursor, bool secrets, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pool);
        if (limit is < 1 or > MaxPage)
        {
            return Invalid($"limit must be from 1 to {MaxPage}.");
        }

        var listed = await _storage.QueryAsync(
            pool.Key, PoolSchema.Users, new QueryRequest(Sort: [new SortSpec("id")], Limit: limit, Cursor: cursor, IncludeTotal: false), cancellationToken);
        if (listed is not QueryResponse page)
        {
            return Fail(listed);
        }

        var users = new List<PoolImportUser>(page.Items.Count);
        foreach (var user in page.Items)
        {
            var exported = new PoolImportUser(
                user.Id, user.Text("email"), user.Flag("email_verified"), user.Text("username"), user.Text("name"), user.Element("metadata"),
                Disabled: user.Number("disabled_at") is not null, CreatedAt: user.Time("joined_at"));
            var identities = await _storage.QueryAsync(
                pool.Key, PoolSchema.Identities, new QueryRequest(PoolStorage.Eq("user_id", user.Id), Limit: 100, IncludeTotal: false), cancellationToken);
            if (identities is not QueryResponse linked)
            {
                return Fail(identities);
            }

            exported = exported with
            {
                Identities = linked.Items.Count == 0 ? null : [.. linked.Items.Select(static item => new PoolImportIdentity(item.Text("provider") ?? string.Empty, item.Text("subject") ?? string.Empty))],
            };
            if (secrets)
            {
                var passkeys = await PasskeysOfAsync(pool, user.Id, cancellationToken);
                if (passkeys is not QueryResponse keys)
                {
                    return Fail(passkeys);
                }

                exported = exported with
                {
                    PasswordHash = user.Text("password_hash"),
                    TotpSecret = user.Text("mfa_secret") is { } secret && crypto.DecryptSecret(secret) is string text ? text : null,
                    RecoveryCodeHashes = user.Text("mfa_secret") is not null && user.Read<string[]>("mfa_recovery") is { Length: > 0 } codes ? [.. codes.Select(ExportRecovery)] : null,
                    Passkeys = keys.Items.Count == 0 ? null : [.. keys.Items.Select(static key => new PoolImportPasskey(
                        key.Text("credential_id") ?? string.Empty, key.Text("cose") ?? string.Empty, key.Number("sign_count") ?? 0, key.Text("name"), key.Time("added_at"), key.Text("rp_id")))],
                };
            }

            users.Add(exported);
        }

        if (secrets && cursor is null)
        {
            var writes = new PoolWrites();
            Record(writes, "users.exported_with_secrets");
            if (await _storage.CommitAsync(pool.Key, writes) is PoolError error)
            {
                return error;
            }
        }

        return new PoolExportResponse(users, page.NextCursor);
    }

    private async ValueTask<PoolError?> CoverLegacyWorkAsync(PoolState state, IReadOnlyList<PoolImportUser> users, CancellationToken cancellationToken)
    {
        var needed = new PoolLegacyWork();
        foreach (var user in users)
        {
            if (PoolPasswords.ReadIdentity(user?.PasswordHash) is { } hash)
            {
                needed = needed.Cover(hash);
            }
        }

        if (!needed.Any)
        {
            return null;
        }

        var covered = await RetryAsync<PoolDone>(async () =>
        {
            var loaded = await LoadAsync(state.Pool, cancellationToken);
            if (loaded is not PoolState current)
            {
                return Fail(loaded);
            }

            return current.Legacy.Covers(needed)
                ? new PoolDone()
                : await _storage.CommitAsync(state.Pool.Key, new PoolWrites().Update(PoolSchema.Pool, current.Document, new()
                {
                    ["legacy_sha1"] = Math.Max(current.Legacy.Sha1, needed.Sha1),
                    ["legacy_sha256"] = Math.Max(current.Legacy.Sha256, needed.Sha256),
                    ["legacy_sha512"] = Math.Max(current.Legacy.Sha512, needed.Sha512),
                }));
        });
        return covered is PoolError uncovered ? uncovered : null;
    }

    private async ValueTask<bool> ExistsAsync(PoolContext pool, PoolImportPlan plan, CancellationToken cancellationToken) =>
        await _storage.GetAsync(pool.Key, PoolSchema.Users, plan.Id, cancellationToken) is not PoolMissing
        || plan.Data["email"] is string email && await _storage.FindAsync(pool.Key, PoolSchema.Users, cancellationToken, ("email", email)) is not PoolMissing
        || plan.Data["username"] is string username && await _storage.FindAsync(pool.Key, PoolSchema.Users, cancellationToken, ("username", username)) is not PoolMissing;

    private async ValueTask<PoolImportRow> ImportOneAsync(PoolContext pool, int index, PoolImportPlan plan, PoolImportRequest request, CancellationToken cancellationToken)
    {
        var result = await RetryAsync<PoolImportRow>(async () =>
        {
            var found = await _storage.GetAsync(pool.Key, PoolSchema.Users, plan.Id, cancellationToken);
            if (found is PoolMissing && !plan.Data.ContainsKey(GivenId))
            {
                found = plan.Data["email"] is string email
                    ? await _storage.FindAsync(pool.Key, PoolSchema.Users, cancellationToken, ("email", email))
                    : await _storage.FindAsync(pool.Key, PoolSchema.Users, cancellationToken, ("username", plan.Data["username"] as string ?? "@"));
            }

            switch (found)
            {
                case PoolError error:
                    return error;
                case PoolMissing:
                    var creates = new PoolWrites();
                    AddCreate(creates, plan);
                    return await _storage.CommitAsync(pool.Key, creates) switch
                    {
                        PoolDone => new PoolImportRow(index, "created", plan.Id),
                        PoolError { Code: PoolStorage.DuplicateCode } => await TakenAsync(pool, plan.Data, null, cancellationToken) is { Code: not "user_id_taken" } taken
                            ? taken
                            : CredentialTaken,
                        PoolError error => error,
                    };
                case StoredDocument existing when request.ReplaceUnverified && plan.Data["email_verified"] is true && Stranger(plan, existing)?.Code == UnprovenAccount.Code:
                    return await ReplaceUnprovenAsync(pool, index, plan, existing, cancellationToken);
                case StoredDocument existing when !request.UpdateExisting:
                    return Stranger(plan, existing) is { } notice
                        ? new PoolImportRow(index, "unchanged", existing.Id, notice.Code, notice.Message)
                        : new PoolImportRow(index, "unchanged", existing.Id);
                case StoredDocument existing when Stranger(plan, existing) is { } stranger:
                    return stranger;
                case StoredDocument existing:
                    return await UpdateImportedAsync(pool, index, plan, existing, cancellationToken);
            }

            return PoolStorage.Conflict;
        });
        return result switch
        {
            PoolImportRow row => row,
            PoolError error => Failed(index, error),
        };
    }

    private async ValueTask<PoolResult<PoolImportRow>> UpdateImportedAsync(
        PoolContext pool, int index, PoolImportPlan plan, StoredDocument existing, CancellationToken cancellationToken)
    {
        var changes = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var field in new[] { "email", "username", "name", "metadata" })
        {
            var before = existing.Data.TryGetValue(field, out var value) && value.ValueKind != JsonValueKind.Null ? value : (JsonElement?)null;
            var after = plan.Data[field] is { } next ? JsonSerializer.SerializeToElement(next, ServerJson.Options) : (JsonElement?)null;
            if (before is null != after is null || before is { } left && after is { } right && !JsonElement.DeepEquals(left, right))
            {
                changes[field] = plan.Data[field];
            }
        }

        var claimed = plan.Data["email_verified"] is true;
        var vouched = claimed && (existing.Flag("imported") || existing.Flag("email_verified"));
        if (vouched != existing.Flag("email_verified") && (changes.ContainsKey("email") || vouched))
        {
            changes["email_verified"] = vouched;
        }

        if (changes.TryGetValue("email", out var moved) && moved is string address)
        {
            if (vouched)
            {
                changes["email_pending"] = null;
            }
            else if (await HasMethodsAsync(pool, existing, cancellationToken) is var used && used is not bool inUse)
            {
                return Fail(used);
            }
            else if (inUse)
            {
                changes.Remove("email");
                changes.Remove("email_verified");
                if (existing.Text("email_pending") != address)
                {
                    changes["email_pending"] = address;
                }
            }
        }

        var replaceable = existing.Text("password_hash") is null || existing.Flag("password_legacy");
        if (replaceable && plan.Data["password_hash"] is string hash && hash != existing.Text("password_hash"))
        {
            changes["password_hash"] = hash;
            changes["password_legacy"] = plan.Data["password_legacy"];
            changes.TryAdd("email_pending", null);
        }

        var disable = plan.Data["disabled_at"] is not null && existing.Number("disabled_at") is null;
        if (disable)
        {
            changes["disabled_at"] = plan.Data["disabled_at"];
            changes.TryAdd("email_pending", null);
        }

        var lacking = await LacksMethodsAsync(pool, plan, existing, cancellationToken);
        if (lacking is not bool lacks)
        {
            return Fail(lacking);
        }

        var (code, message) = claimed && !vouched
            ? ("email_not_marked_verified", "This account was not made by an import and its email was never verified, so a stranger may have made it. The user can verify the email or reset the password.")
            : lacks
            ? ("sign_in_methods_not_imported", "This user already exists without a second factor, passkey or provider link of this row. They are added only when a user is created.")
            : ((string?)null, (string?)null);
        var writes = new PoolWrites();
        if (changes.Count == 0)
        {
            return new PoolImportRow(index, "unchanged", existing.Id, code, message);
        }

        if (disable && await RevokeSessionsAsync(pool, writes, existing.Id, "user_disabled", null, cancellationToken) is { } unread)
        {
            return unread;
        }

        writes.Update(PoolSchema.Users, existing, changes);

        return await CommitAsync(pool, writes, cancellationToken) switch
        {
            PoolDone => new PoolImportRow(index, "updated", existing.Id, code, message),
            PoolError { Code: PoolStorage.DuplicateCode } => await TakenAsync(pool, changes, existing.Id, cancellationToken),
            PoolError error => error,
        };
    }

    private static readonly PoolError UnprovenAccount = new(
        409, "unverified_account_exists", "Someone signed up with this email and never verified it. To update that account without verifying its email, send its ID in the row. To delete it and create this user with a new ID, send emailVerified in the row and replaceUnverified in the request.");

    private static PoolError? Stranger(PoolImportPlan plan, StoredDocument existing) =>
        plan.Data.ContainsKey(GivenId) || existing.Flag("imported") ? null
        : plan.Data["email"] is null ? UsernameTaken
        : existing.Flag("email_verified") ? null
        : UnprovenAccount;

    private async ValueTask<PoolResult<PoolImportRow>> ReplaceUnprovenAsync(
        PoolContext pool, int index, PoolImportPlan plan, StoredDocument existing, CancellationToken cancellationToken)
    {
        var writes = new PoolWrites();
        if ((await ForgetAddressesAsync(pool, existing.Id, cancellationToken)
            ?? await RevokeSessionsAsync(pool, writes, existing.Id, "account_replaced", null, cancellationToken)
            ?? await DropTokensAsync(pool, writes, existing.Id, cancellationToken)) is { } unread)
        {
            return unread;
        }

        writes.Delete(PoolSchema.Users, existing);
        AddCreate(writes, plan);
        Record(writes, "user.unverified_account_replaced", plan.Id, detail: existing.Id);
        return await CommitAsync(pool, writes, cancellationToken) switch
        {
            PoolDone => new PoolImportRow(index, "created", plan.Id, "unverified_account_replaced", "An account that someone made with this email and never verified was deleted."),
            PoolError { Code: PoolStorage.DuplicateCode } => await TakenAsync(pool, plan.Data, existing.Id, cancellationToken) is { Code: not PoolStorage.ConflictCode } taken ? taken : CredentialTaken,
            PoolError error => error,
        };
    }

    private async ValueTask<PoolResult<bool>> LacksMethodsAsync(PoolContext pool, PoolImportPlan plan, StoredDocument existing, CancellationToken cancellationToken)
    {
        if (plan.Data["mfa_secret"] is not null && existing.Text("mfa_secret") is null)
        {
            return true;
        }

        if (plan.Passkeys.Count > 0)
        {
            var passkeys = await PasskeysOfAsync(pool, existing.Id, cancellationToken);
            if (passkeys is not QueryResponse kept)
            {
                return Fail(passkeys);
            }

            if (plan.Passkeys.Any(passkey => !kept.Items.Any(item => item.Text("credential_id") == passkey["credential_id"] as string)))
            {
                return true;
            }
        }

        foreach (var identity in plan.Identities)
        {
            switch (await _storage.FindAsync(pool.Key, PoolSchema.Identities, cancellationToken, ("provider", identity.Provider), ("subject", identity.Subject)))
            {
                case PoolError error:
                    return error;
                case StoredDocument link when link.Text("user_id") == existing.Id:
                    break;
                case StoredDocument or PoolMissing:
                    return true;
            }
        }

        return false;
    }

    private static readonly PoolError CredentialTaken = new(409, "credential_taken", "A passkey or social identity of this user belongs to another user.");

    private const string GivenId = "$given_id";

    private static void AddCreate(PoolWrites writes, PoolImportPlan plan)
    {
        writes.Create(PoolSchema.Users, plan.Id, plan.Data.Where(static pair => pair.Key != GivenId).ToDictionary(StringComparer.Ordinal));
        AddMethods(writes, plan, plan.Id);
    }

    private static void AddMethods(PoolWrites writes, PoolImportPlan plan, string userId)
    {
        foreach (var passkey in plan.Passkeys)
        {
            writes.Create(PoolSchema.Passkeys, null, new Dictionary<string, object?>(passkey, StringComparer.Ordinal) { ["user_id"] = userId });
        }

        foreach (var identity in plan.Identities)
        {
            writes.Create(PoolSchema.Identities, null, new() { ["user_id"] = userId, ["provider"] = identity.Provider, ["subject"] = identity.Subject });
        }
    }

    private PoolImportPrepared Plan(PoolImportUser user)
    {
        var email = PoolRules.Email(user.Email);
        var username = user.Username is { } given && PoolRules.Email(given) is { } same && same == email ? null : PoolRules.Username(user.Username);
        if (user.Id is not null && !PoolRules.IsUserId(user.Id))
        {
            return Invalid(Identifiers.InvalidDocumentIdMessage);
        }

        if (user.Email is { Length: > 0 } && email is null)
        {
            return Invalid("email is not a valid email address.");
        }

        if (email is null && username is null)
        {
            return Invalid("A user needs an email, or a username without spaces and @.");
        }

        if (!PoolRules.IsName(user.Name) || !PoolRules.IsMetadata(user.Metadata))
        {
            return Invalid("name has at most 200 characters and metadata is an object of at most 16 KiB.");
        }

        var legacy = PoolPasswords.ReadIdentity(user.PasswordHash) is not null;
        if (user.PasswordHash is { Length: > 0 } hash && !legacy && !PoolPasswords.IsOwnFormat(hash))
        {
            return new PoolError(400, "password_hash_not_supported",
                "Use an ASP.NET Core Identity hash (v2, or v3 with 1,000 to 600,000 iterations) or a password hash from an export of a user pool.");
        }

        string? totp = null;
        if (user.TotpSecret is { Length: > 0 })
        {
            if (!TotpCodec.TryBase32Decode(user.TotpSecret, out var bytes) || bytes.Length is < 10 or > 64)
            {
                return Invalid("totpSecret must be a base32 secret of 10 to 64 bytes.");
            }

            totp = crypto.EncryptSecret(TotpCodec.Base32Encode(bytes));
        }

        var recovery = (user.RecoveryCodeHashes ?? []).Select(ReadRecovery).ToArray();
        if (recovery.Length > 20 || recovery.Contains(null))
        {
            return Invalid("recoveryCodeHashes holds at most 20 SHA-256 hashes in hex, or hashes from an export of a user pool.");
        }

        var passkeys = new List<Dictionary<string, object?>>();
        foreach (var passkey in user.Passkeys ?? [])
        {
            if (passkey is null || passkey.SignCount is < 0 or > uint.MaxValue || !CryptoService.TryBase64UrlDecode(passkey.CredentialId, out var credential) || credential.Length is 0 or > 1023
                || passkey.RpId is not null && !PoolRules.IsDomain(passkey.RpId)
                || WebAuthnVerifier.ReadCoseKey(passkey.PublicKeyCose) is not (int algorithm, string spki) || passkeys.Count >= MaxPasskeys)
            {
                return Invalid($"passkeys holds at most {MaxPasskeys} entries, each with a base64url credentialId and an ES256 or RS256 publicKeyCose.");
            }

            passkeys.Add(PasskeyData(
                string.Empty,
                new VerifiedAttestation(CryptoService.Base64UrlEncode(credential), algorithm, spki, passkey.SignCount),
                passkey.PublicKeyCose,
                passkey.Name is { Length: > 0 and <= 80 } name ? name : "Passkey",
                (passkey.CreatedAt ?? time.GetUtcNow()).ToUnixTimeMilliseconds(),
                passkey.RpId));
        }

        var identities = user.Identities ?? [];
        if (identities.Count > 10 || identities.Any(static item => item is not { Provider: "google" or "github", Subject.Length: > 0 and <= 255 }))
        {
            return Invalid("identities holds google or github with the user's subject at that provider.");
        }

        var data = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["email"] = email,
            ["email_verified"] = user.EmailVerified && email is not null,
            ["imported"] = true,
            ["username"] = username,
            ["name"] = user.Name is { Length: > 0 } ? user.Name : null,
            ["metadata"] = user.Metadata,
            ["password_hash"] = user.PasswordHash is { Length: > 0 } ? user.PasswordHash : null,
            ["password_legacy"] = legacy,
            ["disabled_at"] = user.Disabled ? Now() : null,
            ["mfa_secret"] = totp,
            ["mfa_recovery"] = totp is null ? null : recovery,
            ["joined_at"] = (user.CreatedAt ?? time.GetUtcNow()).ToUnixTimeMilliseconds(),
        };
        if (user.Id is not null)
        {
            data[GivenId] = true;
        }

        return new PoolImportPlan(user.Id ?? NewId(), data, passkeys, identities);
    }

    private static PoolImportRow Failed(int index, PoolError error) => new(index, "failed", null, error.Code, error.Message);
}
