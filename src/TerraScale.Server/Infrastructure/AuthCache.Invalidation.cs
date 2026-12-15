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
    private const string KeyUsageEntryPrefix = "used_";
    private const string AuthLedgerCollection = AuthLedger.Collection;

    private static readonly HashSet<string> UnrelatedCollections = new(StringComparer.Ordinal)
    {
        "analytics_nodes",
        "analytics_rollups",
        "analytics_stops",
        "audit_logs",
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
        "hosted_apps",
        "hosted_payments",
        "hosted_releases",
        "hosted_state",
        "hosted_users",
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
        "project_invites",
        SystemStore.ProjectFilePurgesCol,
        SystemStore.TenantsCol,
        SystemStore.TenancySettingsCol,
        Features.Databases.SchemaVersions.SchemaTemplateStore.TemplatesCollection,
        Features.Databases.SchemaVersions.SchemaTemplateStore.RolloutsCollection,
        Features.Databases.SchemaVersions.SchemaRolloutJobStore.JobsCollection,
        Features.Databases.SchemaVersions.SchemaRolloutJobStore.ItemsCollection,
        Features.Databases.SchemaVersions.SchemaRolloutJobStore.ControlsCollection,
        Features.Tenancy.PersonalTenantJobs.JobsCollection,
        Features.Tenancy.PersonalTenantJobs.ProgressCollection,
        "signing_keys",
        "social_accounts",
        "social_states",
        "subscriptions",
        "usage",
        "usage_requests",
        "request_budgets",
        "storage_budgets",
        "request_alerts",
        "user_mfa",
        "webhook_deliveries",
        "webhooks",
    };

    private readonly record struct Unaffected;

    private readonly record struct FlushEverything;

    private readonly record struct UnknownKeysStale;

    private readonly record struct SessionAdded(string SessionId, string? TokenHash);

    private readonly record struct SessionChanged(string SessionId, bool MayCreate);

    private readonly record struct UserProfileWritten(string UserId, string? Email, string? Name);

    private readonly record struct UserSessionsRevoked(string UserId);

    private readonly union Invalidation(Unaffected, FlushEverything, UnknownKeysStale, SessionAdded, SessionChanged, UserProfileWritten, UserSessionsRevoked);

    private readonly record struct CacheDrop(bool Everything, bool UnknownKeys, bool UnknownSessions, bool Sessions, IReadOnlyList<string> Credentials)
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
        if (!PlatformStorage.IsIdentityStore(batch.DatabaseKey))
        {
            return;
        }

        var invalidations = new Invalidation[batch.Entries.Count];
        for (var i = 0; i < invalidations.Length; i++)
        {
            var entry = batch.Entries[i];
            invalidations[i] = batch.SeqsChangingOtherRows.Contains(entry.Seq) ? new FlushEverything() : Classify(entry, remote);
        }

        lock (_gate)
        {
            foreach (var invalidation in invalidations)
            {
                Drop(invalidation switch
                {
                    Unaffected => CacheDrop.Nothing,
                    FlushEverything => CacheDrop.Nothing with { Everything = true },
                    UnknownKeysStale => CacheDrop.Nothing with { UnknownKeys = true },
                    SessionAdded added => CacheDrop.Nothing with { UnknownSessions = true, Credentials = SessionCredentials(added.SessionId, added.TokenHash) },
                    SessionChanged changed => new CacheDrop(false, false, changed.MayCreate, true, SessionCredentials(changed.SessionId, null)),
                    UserProfileWritten written => CacheDrop.Nothing with { Sessions = true, Credentials = StaleProfileCredentials(written) },
                    UserSessionsRevoked revoked => CacheDrop.Nothing with { Sessions = true, Credentials = UserCredentials(revoked.UserId) },
                });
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
                || !string.Equals(session.Name, name, StringComparison.Ordinal))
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
        var (email, name) = ReadDataStrings(entry.Payload, "email", "name");
        return new UserProfileWritten(userId, email, name);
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
}
