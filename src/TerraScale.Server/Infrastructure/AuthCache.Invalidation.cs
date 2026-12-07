using TerraScale.Engine;
using TerraScale.Engine.Replication;

namespace TerraScale.Server.Infrastructure;

public sealed partial class AuthCache
{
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

    private enum Invalidation
    {
        None,
        SessionAdded,
        SessionChanged,
        Everything,
    }

    private void OnCommitted(CommittedOpBatch batch)
    {
        if (!string.Equals(batch.DatabaseKey, DocumentEngine.SystemDatabaseKey, StringComparison.Ordinal))
        {
            return;
        }

        lock (_gate)
        {
            foreach (var entry in batch.Entries)
            {
                Apply(entry);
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

    private void Apply(OpLogEntry entry)
    {
        switch (Classify(entry))
        {
            case Invalidation.None:
                return;
            case Invalidation.SessionAdded:
                _unknownSessions.Clear();
                break;
            case Invalidation.SessionChanged:
                _unknownSessions.Clear();
                if (entry.DocId is { } sessionId && _sessionHashes.TryGetValue(sessionId, out var tokenHash))
                {
                    _credentials.Remove(tokenHash);
                }

                break;
            case Invalidation.Everything:
                ClearEverything();
                return;
        }

        _generation++;
    }

    private void ClearEverything()
    {
        _credentials.Clear();
        _sessionHashes.Clear();
        _unknownKeys.Clear();
        _unknownSessions.Clear();
        _projects.Clear();
        _databases.Clear();
        _memberships.Clear();
        _generation++;
    }

    private static Invalidation Classify(OpLogEntry entry)
    {
        var documentOp = entry.Kind is OpLogKinds.DocumentInsert or OpLogKinds.DocumentUpdate or OpLogKinds.DocumentUpsert or OpLogKinds.DocumentDelete;
        if (!documentOp || entry.DocId is null)
        {
            return Invalidation.Everything;
        }

        if (UnrelatedCollections.Contains(entry.Collection))
        {
            return Invalidation.None;
        }

        if (string.Equals(entry.Collection, ApiKeyLedgerCollection, StringComparison.Ordinal)
            && entry.DocId.StartsWith(KeyUsageEntryPrefix, StringComparison.Ordinal))
        {
            return Invalidation.None;
        }

        if (string.Equals(entry.Collection, SessionsCollection, StringComparison.Ordinal))
        {
            return entry.Kind == OpLogKinds.DocumentInsert ? Invalidation.SessionAdded : Invalidation.SessionChanged;
        }

        return Invalidation.Everything;
    }
}
