using System.Text.Json;

namespace TerraScale.Server.Features.Realtime;

public sealed record SystemChangeScope(string? ProjectId, string? OwnerId, bool Global);

public sealed class SystemChangeScopes
{
    public const int Capacity = 16_384;

    private const string ProjectsCollection = "projects";
    private const string SubscriptionsCollection = "subscriptions";
    private const string PlansCollection = "plans";

    private readonly Lock _gate = new();
    private readonly Dictionary<string, SystemChangeScope> _known = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _known.Count;
            }
        }
    }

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
            return Forget(key);
        }

        var resolved = FromPayload(collection, documentId, payload);
        if (resolved is not null)
        {
            Remember(key, resolved);
            return resolved;
        }

        return Lookup(key);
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

            return Text(data, "project_id") is { } projectId ? new SystemChangeScope(projectId, null, Global: false) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement data, string name) =>
        data.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text
            ? text
            : null;

    private void Remember(string key, SystemChangeScope scope)
    {
        lock (_gate)
        {
            if (_known.TryAdd(key, scope))
            {
                _order.Enqueue(key);
                while (_order.Count > Capacity && _order.TryDequeue(out var oldest))
                {
                    _known.Remove(oldest);
                }

                return;
            }

            _known[key] = scope;
        }
    }

    private SystemChangeScope? Lookup(string key)
    {
        lock (_gate)
        {
            return _known.GetValueOrDefault(key);
        }
    }

    private SystemChangeScope? Forget(string key)
    {
        lock (_gate)
        {
            return _known.Remove(key, out var scope) ? scope : null;
        }
    }
}
