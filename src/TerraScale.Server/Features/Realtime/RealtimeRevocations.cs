using System.Text.Json;
using TerraScale.Engine.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Realtime;

public readonly record struct EndWatchers(string WatchKey, string EventType, string Reason);

public readonly record struct RecheckUser(string UserId);

public readonly record struct RecheckKey(string KeyId);

public readonly record struct RecheckEveryUser;

public readonly record struct NoStreamEffect;

public readonly union StreamTrigger(EndWatchers, RecheckUser, RecheckKey, RecheckEveryUser, NoStreamEffect);

public static class RealtimeRevocations
{
    private const string ApiKeysCollection = "api_keys";
    private const string ApiKeyLedgerCollection = "api_key_ledger";
    private const string ProjectsCollection = "projects";
    private const string DatabasesCollection = "databases";
    private const string UsersCollection = "users";
    private const string ProjectMembersCollection = "project_members";
    private const string RevokedKeyPrefix = "revoked_";
    private const string RetiredKeyPrefix = "retired_";

    public static StreamTrigger Classify(OpLogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.DocId is not { Length: > 0 } docId)
        {
            return new NoStreamEffect();
        }

        var kind = entry.Kind;
        if (string.Equals(kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal))
        {
            return entry.Collection switch
            {
                ApiKeysCollection => new EndWatchers(RealtimeAdmission.WatchKey(ApiKeysCollection, docId), RealtimeEventTypes.Revoked, "api_key_revoked"),
                ProjectsCollection => new EndWatchers(RealtimeAdmission.WatchKey(ProjectsCollection, docId), RealtimeEventTypes.Closed, "project_deleted"),
                DatabasesCollection => new EndWatchers(RealtimeAdmission.WatchKey(DatabasesCollection, docId), RealtimeEventTypes.Closed, "database_deleted"),
                UsersCollection => new RecheckUser(docId),
                _ => new NoStreamEffect(),
            };
        }

        var update = string.Equals(kind, OpLogKinds.DocumentUpdate, StringComparison.Ordinal)
            || string.Equals(kind, OpLogKinds.DocumentUpsert, StringComparison.Ordinal);
        if (!update && !string.Equals(kind, OpLogKinds.DocumentInsert, StringComparison.Ordinal))
        {
            return new NoStreamEffect();
        }

        return entry.Collection switch
        {
            AuthLedger.Collection => ClassifyAuthLedger(entry, docId),
            ApiKeyLedgerCollection when docId.StartsWith(RevokedKeyPrefix, StringComparison.Ordinal) =>
                new EndWatchers(RealtimeAdmission.WatchKey(ApiKeysCollection, docId[RevokedKeyPrefix.Length..]), RealtimeEventTypes.Revoked, "api_key_revoked"),
            ApiKeyLedgerCollection when docId.StartsWith(RetiredKeyPrefix, StringComparison.Ordinal) =>
                DataString(entry.Payload, "key_id") is { } keyId ? new RecheckKey(keyId) : new NoStreamEffect(),
            ApiKeysCollection when update => new RecheckKey(docId),
            ProjectMembersCollection when update => UserOrEveryone(DataString(entry.Payload, "user_id")),
            _ => new NoStreamEffect(),
        };
    }

    private static StreamTrigger ClassifyAuthLedger(OpLogEntry entry, string docId)
    {
        if (docId.StartsWith(AuthLedger.SessionPrefix, StringComparison.Ordinal)
            || docId.StartsWith(AuthLedger.MembershipPrefix, StringComparison.Ordinal))
        {
            return UserOrEveryone(DataString(entry.Payload, "user_id"));
        }

        if (docId.StartsWith(AuthLedger.UserPrefix, StringComparison.Ordinal)
            || docId.StartsWith(AuthLedger.DeletedPrefix, StringComparison.Ordinal))
        {
            return UserOrEveryone(DataString(entry.Payload, "subject"));
        }

        return new NoStreamEffect();
    }

    private static StreamTrigger UserOrEveryone(string? userId) =>
        userId is { Length: > 0 } id ? new RecheckUser(id) : new RecheckEveryUser();

    private static string? DataString(string payload, string field)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("data", out var data)
                && data.ValueKind == JsonValueKind.Object
                && data.TryGetProperty(field, out var value)
                && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
