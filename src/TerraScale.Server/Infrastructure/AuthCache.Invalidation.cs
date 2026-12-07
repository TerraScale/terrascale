using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Replication;

namespace TerraScale.Server.Infrastructure;

public sealed partial class AuthCache
{
    private const string UsersCollection = "users";
    private const string SessionsCollection = "sessions";
    private const string ApiKeyLedgerCollection = "api_key_ledger";
    private const string KeyUsageEntryPrefix = "used_";

    private static readonly HashSet<string> UnrelatedCollections = new(StringComparer.Ordinal)
    {
        "audit_logs",
        "backups",
        "billing_events",
        "buckets",
        "db_restore_epochs",
        "db_storage_residency",
        "db_storage_state",
        "email_verification_tokens",
        "mail_outbox",
        "mfa_challenges",
        "oauth_clients",
        "oauth_codes",
        "oauth_consumed_consents",
        "oauth_refresh_tokens",
        "objects",
        "password_reset_tokens",
        "pending_s3_purges",
        "plans",
        "project_invites",
        "signing_keys",
        "social_accounts",
        "social_states",
        "subscriptions",
        "usage",
        "usage_requests",
        "user_mfa",
        "webhook_deliveries",
        "webhooks",
    };

    private readonly record struct Unaffected;

    private readonly record struct FlushEverything;

    private readonly record struct SessionAdded(string SessionId, string? TokenHash);

    private readonly record struct SessionChanged(string SessionId, bool MayCreate);

    private readonly record struct UserProfileWritten(string UserId, string? Email, string? Name);

    private readonly union Invalidation(Unaffected, FlushEverything, SessionAdded, SessionChanged, UserProfileWritten);

    private void OnCommitted(CommittedOpBatch batch, bool remote)
    {
        if (!string.Equals(batch.DatabaseKey, DocumentEngine.SystemDatabaseKey, StringComparison.Ordinal))
        {
            return;
        }

        var invalidations = new Invalidation[batch.Entries.Count];
        for (var i = 0; i < invalidations.Length; i++)
        {
            invalidations[i] = Classify(batch.Entries[i], remote);
        }

        lock (_gate)
        {
            foreach (var invalidation in invalidations)
            {
                _ = invalidation switch
                {
                    Unaffected => 0,
                    FlushEverything => ClearEverything(),
                    SessionAdded added => ApplySessionAdded(added),
                    SessionChanged changed => ApplySessionChanged(changed),
                    UserProfileWritten written => ApplyUserProfileWritten(written),
                };
            }
        }
    }

    private void OnRestored(DatabaseRestoredEvent restored)
    {
        if (string.Equals(restored.DatabaseKey, DocumentEngine.SystemDatabaseKey, StringComparison.Ordinal))
        {
            FlushAll();
        }
    }

    private void OnDeleted(TerraScale.Engine.DatabaseDeletedEvent deleted)
    {
        if (string.Equals(deleted.DatabaseKey, DocumentEngine.SystemDatabaseKey, StringComparison.Ordinal))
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

    private int ApplySessionAdded(SessionAdded added)
    {
        _unknownSessions.Clear();
        _unknownSessionGeneration++;
        if (_sessionHashes.TryGetValue(added.SessionId, out var cachedHash))
        {
            _credentials.Remove(cachedHash);
        }

        if (added.TokenHash is { } tokenHash)
        {
            _credentials.Remove(tokenHash);
        }

        return 0;
    }

    private int ApplySessionChanged(SessionChanged changed)
    {
        if (changed.MayCreate)
        {
            _unknownSessions.Clear();
            _unknownSessionGeneration++;
        }

        if (_sessionHashes.TryGetValue(changed.SessionId, out var tokenHash))
        {
            _credentials.Remove(tokenHash);
        }

        _sessionGeneration++;
        return 0;
    }

    private int ApplyUserProfileWritten(UserProfileWritten written)
    {
        if (_userSessionHashes.TryGetValue(written.UserId, out var hashes))
        {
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

            foreach (var tokenHash in stale)
            {
                _credentials.Remove(tokenHash);
            }
        }

        _sessionGeneration++;
        return 0;
    }

    private int ClearEverything()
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
        return 0;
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

        if (string.Equals(entry.Collection, ApiKeyLedgerCollection, StringComparison.Ordinal))
        {
            return docId.StartsWith(KeyUsageEntryPrefix, StringComparison.Ordinal) ? new Unaffected() : new FlushEverything();
        }

        if (string.Equals(entry.Collection, SessionsCollection, StringComparison.Ordinal))
        {
            return entry.Kind == OpLogKinds.DocumentInsert
                ? new SessionAdded(docId, ReadDataStrings(entry.Payload, "token_hash", null).First)
                : new SessionChanged(docId, entry.Kind != OpLogKinds.DocumentDelete);
        }

        if (string.Equals(entry.Collection, UsersCollection, StringComparison.Ordinal))
        {
            return ClassifyUserWrite(entry, docId, remote);
        }

        return new FlushEverything();
    }

    private static Invalidation ClassifyUserWrite(OpLogEntry entry, string userId, bool remote)
    {
        if (entry.Kind == OpLogKinds.DocumentDelete || (remote && entry.Kind == OpLogKinds.DocumentInsert))
        {
            return new FlushEverything();
        }

        if (entry.Kind == OpLogKinds.DocumentInsert)
        {
            return new Unaffected();
        }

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
