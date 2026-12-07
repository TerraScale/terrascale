using System.Text.Json;
using TerraScale.Engine.Storage;
using TerraScale.Server.Infrastructure;
using TerraScale.Server.Infrastructure.Mail;

namespace TerraScale.Server.Features.Realtime;

public sealed record SystemChangeScope(string? ProjectId, string? OwnerId, bool Global);

public sealed class SystemChangeScopes
{
    public const int Capacity = 16_384;

    private const string ProjectsCollection = "projects";
    private const string SubscriptionsCollection = "subscriptions";
    private const string PlansCollection = "plans";

    private readonly BoundedLruCache<SystemChangeScope> _known = new(Capacity);

    public int Count => _known.Count;

    public SystemChangeScope? Resolve(string collection, string documentId, string eventType, string payload)
    {
        ArgumentNullException.ThrowIfNull(collection);
        ArgumentNullException.ThrowIfNull(documentId);
        if (string.Equals(collection, PlansCollection, StringComparison.Ordinal))
        {
            return new SystemChangeScope(null, null, Global: true);
        }

        var key = $"{collection}\u001f{documentId}";
        if (string.Equals(eventType, RealtimeEventTypes.Delete, StringComparison.Ordinal))
        {
            var forgotten = _known.TryGet(key, out var previous) ? previous : null;
            _known.Remove(key);
            return forgotten;
        }

        if (FromPayload(collection, documentId, payload) is { } resolved)
        {
            _known.Set(key, resolved);
            return resolved;
        }

        return _known.TryGet(key, out var cached) ? cached : null;
    }

    private static SystemChangeScope? FromPayload(string collection, string documentId, string payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (string.Equals(collection, ProjectsCollection, StringComparison.Ordinal))
            {
                return new SystemChangeScope(documentId, Text(data, "owner_id"), Global: false);
            }

            if (string.Equals(collection, SubscriptionsCollection, StringComparison.Ordinal))
            {
                return Text(data, "user_id") is { } userId ? new SystemChangeScope(null, userId, Global: false) : null;
            }

            if (string.Equals(collection, MailOutboxStore.CollectionName, StringComparison.Ordinal))
            {
                return MailScope(data);
            }

            return Text(data, "project_id") is { } projectId ? new SystemChangeScope(projectId, null, Global: false) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static SystemChangeScope MailScope(JsonElement data) =>
        Text(data, "project_id") is { } projectId ? new SystemChangeScope(projectId, null, Global: false)
        : Text(data, "user_id") is { } userId ? new SystemChangeScope(null, userId, Global: false)
        : new SystemChangeScope(PlatformIdentity.ProjectId, null, Global: false);

    private static string? Text(JsonElement data, string name) =>
        data.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text
            ? text
            : null;
}
