using System.Globalization;
using System.Text;
using System.Text.Json;
using TerraScale.Engine.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Webhooks;

public sealed record DocumentSnapshotShape(string? Id, string? CreatedAt, string? UpdatedAt, Dictionary<string, JsonElement>? Data);

public readonly union OpLogEventData(DocumentEventData, LifecycleEventData);

public sealed record OpLogWebhookEvent(string EventType, OpLogEventData Data)
{
    public string? Database => Data switch
    {
        DocumentEventData document => document.Database,
        LifecycleEventData lifecycle => lifecycle.Database,
    };

    public string Serialize(string eventId, string projectId, DateTimeOffset occurredAt) => Data switch
    {
        DocumentEventData document => WebhookPayloads.Serialize(eventId, EventType, projectId, occurredAt, document),
        LifecycleEventData lifecycle => WebhookPayloads.Serialize(eventId, EventType, projectId, occurredAt, lifecycle),
    };
}

public sealed record DatabaseCreatedOpLogEvent(string ProjectId, OpLogWebhookEvent Event);

public sealed partial class WebhookEventBridge
{
    public const int MaxInlineDocumentBytes = 64 * 1024;

    private const string ProjectDatabasePrefix = "p_";

    private const string DatabasesCollection = "databases";

    private static readonly string[] ProjectOpLogEvents = [.. WebhookEventTypes.Document, .. WebhookEventTypes.Collection];

    public static bool TryParseDatabaseKey(string databaseKey, out string projectId, out string database)
    {
        projectId = string.Empty;
        database = string.Empty;
        if (UserPools.PoolNames.IsPoolKey(databaseKey) || !TryGetProjectId(databaseKey, out var project))
        {
            return false;
        }

        projectId = project.ToString();
        database = databaseKey[(ProjectDatabasePrefix.Length + project.Length + 1)..];
        return true;
    }

    private static bool TryGetProjectId(string databaseKey, out ReadOnlySpan<char> projectId)
    {
        projectId = default;
        if (!databaseKey.StartsWith(ProjectDatabasePrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var rest = databaseKey.AsSpan(ProjectDatabasePrefix.Length);
        var separator = rest.IndexOf('_');
        if (separator <= 0 || separator == rest.Length - 1)
        {
            return false;
        }

        projectId = rest[..separator];
        return true;
    }

    private static bool SubscribesToAny(WebhookRecord hook, IReadOnlyList<string> eventTypes)
    {
        foreach (var eventType in eventTypes)
        {
            if (hook.Subscribes(eventType))
            {
                return true;
            }
        }

        return false;
    }

    private static DateTimeOffset? ParseCommittedAt(string createdAt) =>
        DateTimeOffset.TryParse(createdAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var committed)
            ? committed
            : null;

    private static OpLogWebhookEvent? MapProjectEntry(string database, OpLogEntry entry)
    {
        switch (entry.Kind)
        {
            case OpLogKinds.CollectionCreate when entry.Collection.Length > 0:
                return new OpLogWebhookEvent(WebhookEventTypes.CollectionCreated, new LifecycleEventData(Database: database, Collection: entry.Collection));
            case OpLogKinds.CollectionDrop when entry.Collection.Length > 0:
                return new OpLogWebhookEvent(WebhookEventTypes.CollectionDeleted, new LifecycleEventData(Database: database, Collection: entry.Collection));
            case OpLogKinds.DocumentDelete:
                return new OpLogWebhookEvent(
                    WebhookEventTypes.DocumentDeleted,
                    new DocumentEventData(database, entry.Collection, entry.DocId ?? string.Empty, null, false));
            case OpLogKinds.DocumentInsert or OpLogKinds.DocumentUpdate or OpLogKinds.DocumentUpsert:
                var snapshot = ParseSnapshot(entry.Payload);
                var include = Encoding.UTF8.GetByteCount(entry.Payload) <= MaxInlineDocumentBytes;
                var eventType = entry.Kind == OpLogKinds.DocumentInsert
                    || (entry.Kind == OpLogKinds.DocumentUpsert
                        && snapshot is { CreatedAt: { } created, UpdatedAt: { } updated }
                        && string.Equals(created, updated, StringComparison.Ordinal))
                    ? WebhookEventTypes.DocumentCreated
                    : WebhookEventTypes.DocumentUpdated;
                return new OpLogWebhookEvent(
                    eventType,
                    new DocumentEventData(database, entry.Collection, entry.DocId ?? snapshot?.Id ?? string.Empty, include ? snapshot?.Data : null, !include));
            default:
                return null;
        }
    }

    private static DatabaseCreatedOpLogEvent? MapDatabaseCreated(OpLogEntry entry) =>
        ParseSnapshot(entry.Payload)?.Data is { } data
        && (!data.TryGetValue("fork", out var fork) || fork.ValueKind != JsonValueKind.Object)
        && TryReadString(data, "project_id", out var projectId)
        && TryReadString(data, "name", out var name)
            ? new DatabaseCreatedOpLogEvent(projectId, new OpLogWebhookEvent(WebhookEventTypes.DatabaseCreated, new LifecycleEventData(Database: name)))
            : null;

    private static bool TryReadString(Dictionary<string, JsonElement> data, string name, out string value)
    {
        value = string.Empty;
        if (data.TryGetValue(name, out var element) && element.ValueKind == JsonValueKind.String && element.GetString() is { Length: > 0 } text)
        {
            value = text;
            return true;
        }

        return false;
    }

    private static DocumentSnapshotShape? ParseSnapshot(string payload)
    {
        try
        {
            return JsonSerializer.Deserialize<DocumentSnapshotShape>(payload, ServerJson.Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
