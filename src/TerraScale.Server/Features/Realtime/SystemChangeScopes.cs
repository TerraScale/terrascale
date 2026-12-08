using System.Text.Json;
using TerraScale.Server.Infrastructure;
using TerraScale.Server.Infrastructure.Mail;

namespace TerraScale.Server.Features.Realtime;

public sealed record SystemChangeScope(string? ProjectId, string? OwnerId, bool Global);

public static class SystemChangeScopes
{
    private const string ProjectsCollection = "projects";
    private const string SubscriptionsCollection = "subscriptions";
    private const string PlansCollection = "plans";
    private const string DataProperty = "data";
    private const string RefsProperty = "refs";

    public static SystemChangeScope? Resolve(string collection, string documentId, string eventType, string payload)
    {
        ArgumentNullException.ThrowIfNull(collection);
        ArgumentNullException.ThrowIfNull(documentId);
        if (string.Equals(collection, PlansCollection, StringComparison.Ordinal))
        {
            return new SystemChangeScope(null, null, Global: true);
        }

        var delete = string.Equals(eventType, RealtimeEventTypes.Delete, StringComparison.Ordinal);
        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty(delete ? RefsProperty : DataProperty, out var fields)
                && fields.ValueKind == JsonValueKind.Object)
            {
                return FromFields(collection, documentId, fields);
            }

            return delete ? FromFields(collection, documentId, default) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static SystemChangeScope? FromFields(string collection, string documentId, JsonElement fields)
    {
        if (string.Equals(collection, ProjectsCollection, StringComparison.Ordinal))
        {
            return new SystemChangeScope(documentId, Text(fields, "owner_id"), Global: false);
        }

        if (string.Equals(collection, SubscriptionsCollection, StringComparison.Ordinal))
        {
            return Text(fields, "user_id") is { } userId ? new SystemChangeScope(null, userId, Global: false) : null;
        }

        if (string.Equals(collection, MailOutboxStore.CollectionName, StringComparison.Ordinal))
        {
            return MailScope(fields);
        }

        return Text(fields, "project_id") is { } projectId ? new SystemChangeScope(projectId, null, Global: false) : null;
    }

    private static SystemChangeScope MailScope(JsonElement fields) =>
        Text(fields, "project_id") is { } projectId ? new SystemChangeScope(projectId, null, Global: false)
        : Text(fields, "user_id") is { } userId ? new SystemChangeScope(null, userId, Global: false)
        : new SystemChangeScope(PlatformIdentity.ProjectId, null, Global: false);

    private static string? Text(JsonElement fields, string name) =>
        fields.ValueKind == JsonValueKind.Object
        && fields.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
        && value.GetString() is { Length: > 0 } text
            ? text
            : null;
}
