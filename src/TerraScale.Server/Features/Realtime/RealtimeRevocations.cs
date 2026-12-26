using System.Text.Json;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Projects.Members;
using TerraScale.Server.Features.Projects.Transfers;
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
                SystemStore.ApiKeysCol => new EndWatchers(RealtimeAdmission.WatchKey(SystemStore.ApiKeysCol, docId), RealtimeEventTypes.Revoked, "api_key_revoked"),
                SystemStore.ProjectsCol => new EndWatchers(RealtimeAdmission.WatchKey(SystemStore.ProjectsCol, docId), RealtimeEventTypes.Closed, "project_deleted"),
                SystemStore.DatabasesCol => new EndWatchers(RealtimeAdmission.WatchKey(SystemStore.DatabasesCol, docId), RealtimeEventTypes.Closed, "database_deleted"),
                SystemStore.UsersCol => new RecheckUser(docId),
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
            SystemStore.ApiKeyLedgerCol when docId.StartsWith(SystemStore.RevokedEntryPrefix, StringComparison.Ordinal) =>
                new EndWatchers(RealtimeAdmission.WatchKey(SystemStore.ApiKeysCol, docId[SystemStore.RevokedEntryPrefix.Length..]), RealtimeEventTypes.Revoked, "api_key_revoked"),
            SystemStore.ApiKeyLedgerCol when docId.StartsWith(SystemStore.RetiredEntryPrefix, StringComparison.Ordinal) =>
                DataString(entry.Payload, SystemStore.LedgerKeyIdField) is { } keyId ? new RecheckKey(keyId) : new NoStreamEffect(),
            SystemStore.ApiKeysCol when update => new RecheckKey(docId),
            SystemStore.ProjectsCol when update && DataString(entry.Payload, SystemStore.DeletingAtField) is { Length: > 0 } =>
                new EndWatchers(RealtimeAdmission.WatchKey(SystemStore.ProjectsCol, docId), RealtimeEventTypes.Closed, "project_deleted"),
            ProjectTeamStore.MembersCollection when update => UserOrEveryone(DataString(entry.Payload, "user_id")),
            TransferStore.Collection when string.Equals(DataString(entry.Payload, "state"), TransferStates.Completed, StringComparison.Ordinal) =>
                UserOrEveryone(DataString(entry.Payload, "from_user")),
            _ => new NoStreamEffect(),
        };
    }

    private static StreamTrigger ClassifyAuthLedger(OpLogEntry entry, string docId)
    {
        if (docId.StartsWith(AuthLedger.SessionPrefix, StringComparison.Ordinal))
        {
            return DataString(entry.Payload, "user_id") is { Length: > 0 } userId ? new RecheckUser(userId) : new NoStreamEffect();
        }

        if (docId.StartsWith(AuthLedger.MembershipPrefix, StringComparison.Ordinal)
            || docId.StartsWith(AuthLedger.FamilyPrefix, StringComparison.Ordinal))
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
