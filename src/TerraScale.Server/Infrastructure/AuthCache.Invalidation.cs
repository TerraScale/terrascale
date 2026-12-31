using System.Collections.Frozen;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Replication;

namespace TerraScale.Server.Infrastructure;

public sealed partial class AuthCache
{
    private const string UsersCollection = "users";
    private const string SessionsCollection = "sessions";
    private const string ApiKeyLedgerCollection = "api_key_ledger";
    private const string ApiKeysCollection = "api_keys";
    private const string ProjectsCollection = "projects";
    private const string DatabasesCollection = "databases";
    private const string ProjectMembersCollection = "project_members";
    private const string TenantsCollection = SystemStore.TenantsCol;
    private const string KeyUsageEntryPrefix = "used_";
    private const string AuthLedgerCollection = AuthLedger.Collection;

    private static readonly FrozenSet<string> UnrelatedCollections = new HashSet<string>(StringComparer.Ordinal)
    {
        "analytics_nodes",
        "analytics_rollups",
        "analytics_stops",
        "audit_logs",
        SystemStore.KeyTenantReachCol,
        SystemStore.UsedTenantIdsCol,
        SystemStore.AppRemovalsCol,
        AuthFailures.Collection,
        "auth_features",
        "auth_pages",
        "backups",
        "billing_events",
        "buckets",
        "db_restore_epochs",
        "db_storage_residency",
        "db_storage_state",
        "email_change_tokens",
        "email_verification_tokens",
        "github_trusts",
        "hosted_apps",
        "hosted_app_alert_rules",
        "hosted_app_alert_states",
        "hosted_app_descriptions",
        "hosted_app_error_alert_rules",
        "hosted_app_error_alert_states",
        "hosted_app_error_issues",
        "hosted_app_jobs",
        "hosted_app_secrets",
        "hosted_app_symbols",
        "hosted_app_ticks",
        "hosted_asset_bundles",
        "hosted_auth_clients",
        "hosted_auth_grants",
        "hosted_auth_keys",
        "hosted_auth_logouts",
        "hosted_domain_claims",
        "hosted_domains",
        "hosted_payments",
        "hosted_preview_secrets",
        "hosted_releases",
        "hosted_state",
        "hosted_users",
        "invoice_reviews",
        "login_codes",
        "magic_link_tokens",
        "mail_outbox",
        "mfa_challenges",
        "oauth_authorizations",
        "oauth_clients",
        "oauth_codes",
        "oauth_refresh_tokens",
        "oauth_consumed_consents",
        "oauth_tokens",
        "objects",
        "passkey_challenges",
        "passkeys",
        "password_reset_tokens",
        "pending_s3_purges",
        "plans",
        "platform_layout",
        "project_invites",
        "replication_heartbeats",
        SystemStore.ProjectFilePurgesCol,
        SystemStore.TenancySettingsCol,
        Features.Databases.SchemaVersions.SchemaTemplateStore.TemplatesCollection,
        Features.Databases.SchemaVersions.SchemaTemplateStore.RolloutsCollection,
        Features.Databases.SchemaVersions.SchemaRolloutJobStore.JobsCollection,
        Features.Databases.SchemaVersions.SchemaRolloutJobStore.ItemsCollection,
        Features.Databases.SchemaVersions.SchemaRolloutJobStore.ControlsCollection,
        Features.Tenancy.PersonalTenantJobs.JobsCollection,
        Features.Tenancy.PersonalTenantJobs.ProgressCollection,
        Features.Projects.Transfers.TransferStore.Collection,
        Features.Projects.Transfers.TransferStore.BlocksCollection,
        Features.Projects.Transfers.TransferStore.ReviewsCollection,
        Features.Projects.Transfers.KeyRevokeSchedule.Collection,
        "signing_keys",
        "social_accounts",
        "social_states",
        "stripe_usage",
        "subscriptions",
        "usage",
        "usage_requests",
        "request_budgets",
        "storage_budgets",
        "request_alerts",
        "user_mfa",
        "webhook_deliveries",
        "webhooks",
    }.ToFrozenSet(StringComparer.Ordinal);

    private readonly record struct Unaffected;

    private readonly record struct FlushEverything;

    private readonly record struct UnknownKeysStale;

    private readonly record struct SessionAdded(string SessionId, string? TokenHash);

    private readonly record struct SessionChanged(string SessionId, bool MayCreate);

    private readonly record struct UserProfileWritten(string UserId, string? Email, string? Name, bool? EmailVerified);

    private readonly record struct UserSessionsRevoked(string UserId);

    private readonly record struct TenantChanged(string TenantId);

    private readonly union Invalidation(Unaffected, FlushEverything, UnknownKeysStale, SessionAdded, SessionChanged, UserProfileWritten, UserSessionsRevoked, TenantChanged);

    private readonly record struct CacheDrop(
        bool Everything,
        bool UnknownKeys,
        bool UnknownSessions,
        bool Sessions,
        IReadOnlyList<string> Credentials,
        string? TenantId = null,
        string? UserId = null)
    {
        public static readonly CacheDrop Nothing = new(false, false, false, false, []);
    }

    public void InvalidateFor(CommittedOpBatch batch, bool remote)
    {
        ArgumentNullException.ThrowIfNull(batch);
        OnCommitted(batch, remote);
    }

    private void OnCommitted(CommittedOpBatch batch, bool remote)
    {
        var entries = batch.Entries;
        if (!PlatformStorage.IsIdentityStore(batch.DatabaseKey) || entries.Count == 0)
        {
            return;
        }

        Invalidation[]? invalidations = null;
        var count = 0;
        var flushAll = false;
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var invalidation = batch.SeqsChangingOtherRows.Contains(entry.Seq) ? new FlushEverything() : Classify(entry, remote);
            if (invalidation is Unaffected)
            {
                continue;
            }

            if (invalidation is FlushEverything)
            {
                flushAll = true;
                break;
            }

            invalidations ??= new Invalidation[entries.Count - i];
            invalidations[count++] = invalidation;
        }

        if (!flushAll && count == 0)
        {
            return;
        }

        var notifyAllReadTokens = false;
        List<string>? invalidatedReadCallers = null;

        lock (_gate)
        {
            if (flushAll)
            {
                ClearEverything();
                notifyAllReadTokens = true;
            }
            else
            {
                for (var i = 0; i < count; i++)
                {
                    var item = invalidations![i];
                    if (item is FlushEverything)
                    {
                        notifyAllReadTokens = true;
                    }
                    else if (item is UserSessionsRevoked revoked)
                    {
                        invalidatedReadCallers ??= [];
                        invalidatedReadCallers.Add(revoked.UserId);
                    }
                    else if (item is SessionChanged { MayCreate: false } changed)
                    {
                        if (TryResolveSessionUserId(changed.SessionId) is { } sessionUserId)
                        {
                            invalidatedReadCallers ??= [];
                            invalidatedReadCallers.Add(sessionUserId);
                        }
                        else
                        {
                            notifyAllReadTokens = true;
                        }
                    }

                    Drop(item switch
                    {
                        Unaffected => CacheDrop.Nothing,
                        FlushEverything => CacheDrop.Nothing with { Everything = true },
                        UnknownKeysStale => CacheDrop.Nothing with { UnknownKeys = true },
                        SessionAdded added => CacheDrop.Nothing with { UnknownSessions = true, Credentials = SessionCredentials(added.SessionId, added.TokenHash) },
                        SessionChanged changed => new CacheDrop(false, false, changed.MayCreate, true, SessionCredentials(changed.SessionId, null)),
                        UserProfileWritten written => CacheDrop.Nothing with { Sessions = true, Credentials = StaleProfileCredentials(written), UserId = written.UserId },
                        UserSessionsRevoked revoked => CacheDrop.Nothing with { Sessions = true, Credentials = UserCredentials(revoked.UserId), UserId = revoked.UserId },
                        TenantChanged tenant => CacheDrop.Nothing with { TenantId = tenant.TenantId },
                    });
                }
            }
        }

        if (notifyAllReadTokens)
        {
            NotifyReadTokenInvalidated(null);
        }
        else if (invalidatedReadCallers is not null)
        {
            for (var i = 0; i < invalidatedReadCallers.Count; i++)
            {
                NotifyReadTokenInvalidated(invalidatedReadCallers[i]);
            }
        }
    }

    private void OnRestored(DatabaseRestoredEvent restored)
    {
        if (PlatformStorage.IsIdentityStore(restored.DatabaseKey))
        {
            FlushAll();
        }
    }

    private void OnDeleted(TerraScale.Engine.DatabaseDeletedEvent deleted)
    {
        if (PlatformStorage.IsIdentityStore(deleted.DatabaseKey))
        {
            FlushAll();
        }
    }

    private void FlushAll()
    {
        lock (_gate)
        {
            ClearEverything();
        }

        NotifyReadTokenInvalidated(null);
    }

    private void Drop(CacheDrop drop)
    {
        if (drop.Everything)
        {
            ClearEverything();
            return;
        }

        foreach (var tokenHash in drop.Credentials)
        {
            _credentials.Remove(tokenHash);
        }

        if (drop.UnknownKeys)
        {
            _unknownKeys.Clear();
            _unknownKeyGeneration++;
        }

        if (drop.UnknownSessions)
        {
            _unknownSessions.Clear();
            _unknownSessionGeneration++;
        }

        if (drop.Sessions)
        {
            _sessionGeneration++;
        }

        if (drop.TenantId is { } tenantId)
        {
            _tenants.Remove(tenantId);
            _tenantGeneration++;
        }

        if (drop.UserId is { } userId)
        {
            _users.Remove(userId);
            _userGeneration++;
        }
    }

    private List<string> SessionCredentials(string sessionId, string? tokenHash)
    {
        var credentials = new List<string>(2);
        if (_sessionHashes.TryGetValue(sessionId, out var cachedHash))
        {
            credentials.Add(cachedHash);
        }

        if (tokenHash is not null)
        {
            credentials.Add(tokenHash);
        }

        return credentials;
    }

    private string? TryResolveSessionUserId(string sessionId) =>
        _sessionHashes.TryGetValue(sessionId, out var tokenHash)
        && _credentials.TryPeek(tokenHash, out var credential)
        && credential is CachedSession session
            ? session.UserId
            : null;

    private List<string> UserCredentials(string userId) =>
        _userSessionHashes.TryGetValue(userId, out var hashes) ? [.. hashes] : [];

    private List<string> StaleProfileCredentials(UserProfileWritten written)
    {
        if (!_userSessionHashes.TryGetValue(written.UserId, out var hashes))
        {
            return [];
        }

        var stale = new List<string>(hashes.Count);
        foreach (var tokenHash in hashes)
        {
            if (!_credentials.TryPeek(tokenHash, out var credential)
                || credential is not CachedSession session
                || written.Email is not { } email
                || written.Name is not { } name
                || !string.Equals(session.Email, email, StringComparison.Ordinal)
                || !string.Equals(session.Name, name, StringComparison.Ordinal)
                || (session.EmailVerified is { } cachedVerified && cachedVerified != written.EmailVerified))
            {
                stale.Add(tokenHash);
            }
        }

        return stale;
    }

    private void ClearEverything()
    {
        _credentials.Clear();
        _sessionHashes.Clear();
        _userSessionHashes.Clear();
        _unknownKeys.Clear();
        _unknownSessions.Clear();
        _projects.Clear();
        _databases.Clear();
        _memberships.Clear();
        _tenants.Clear();
        _users.Clear();
        _readKeys.Clear();
        _tokenSigners.Clear();
        _tenantCutoffs.Clear();
        _tenantGeneration++;
        _userGeneration++;
        _generation++;
    }

    private static Invalidation Classify(OpLogEntry entry, bool remote)
    {
        var documentOp = entry.Kind is OpLogKinds.DocumentInsert or OpLogKinds.DocumentUpdate or OpLogKinds.DocumentUpsert or OpLogKinds.DocumentDelete;
        if (!documentOp || entry.DocId is not { } docId)
        {
            return new FlushEverything();
        }

        if (UnrelatedCollections.Contains(entry.Collection))
        {
            return new Unaffected();
        }

        var freshInsert = !remote && entry.Kind == OpLogKinds.DocumentInsert;
        var delete = entry.Kind == OpLogKinds.DocumentDelete;
        return entry.Collection switch
        {
            AuthLedgerCollection => ClassifyLedger(entry, docId, delete),
            ApiKeyLedgerCollection when docId.StartsWith(KeyUsageEntryPrefix, StringComparison.Ordinal) => new Unaffected(),
            SessionsCollection when freshInsert => new SessionAdded(docId, ReadDataStrings(entry.Payload, "token_hash", null).First),
            SessionsCollection => new SessionChanged(docId, !delete),
            UsersCollection when freshInsert => new Unaffected(),
            UsersCollection when !delete => ReadUserProfile(entry, docId),
            ApiKeysCollection when freshInsert => new UnknownKeysStale(),
            TenantsCollection when freshInsert => new Unaffected(),
            TenantsCollection => new TenantChanged(docId),
            ProjectsCollection or DatabasesCollection or ProjectMembersCollection when freshInsert => new Unaffected(),
            _ => new FlushEverything(),
        };
    }

    private static Invalidation ClassifyLedger(OpLogEntry entry, string docId, bool delete)
    {
        if (delete)
        {
            return new Unaffected();
        }

        if (docId.StartsWith(AuthLedger.SessionPrefix, StringComparison.Ordinal))
        {
            return new SessionChanged(docId[AuthLedger.SessionPrefix.Length..], false);
        }

        if (docId.StartsWith(AuthLedger.DeletedPrefix, StringComparison.Ordinal))
        {
            return new FlushEverything();
        }

        if (docId.StartsWith(AuthLedger.UserPrefix, StringComparison.Ordinal))
        {
            return ReadDataStrings(entry.Payload, "subject", null).First is { } userId ? new UserSessionsRevoked(userId) : new FlushEverything();
        }

        return docId.StartsWith(AuthLedger.MembershipPrefix, StringComparison.Ordinal) ? new FlushEverything() : new Unaffected();
    }

    private static UserProfileWritten ReadUserProfile(OpLogEntry entry, string userId)
    {
        try
        {
            using var document = JsonDocument.Parse(entry.Payload);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Object)
            {
                return new UserProfileWritten(userId, null, null, null);
            }

            return new UserProfileWritten(
                userId,
                ReadString(data, "email"),
                ReadString(data, "name"),
                ReadBool(data, "email_verified"));
        }
        catch (JsonException)
        {
            return new UserProfileWritten(userId, null, null, null);
        }
    }

    private static (string? First, string? Second) ReadDataStrings(string payload, string first, string? second)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Object)
            {
                return (null, null);
            }

            return (ReadString(data, first), second is null ? null : ReadString(data, second));
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    private static string? ReadString(JsonElement data, string field) =>
        data.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool? ReadBool(JsonElement data, string field) =>
        data.TryGetProperty(field, out var value)
        && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;
}
