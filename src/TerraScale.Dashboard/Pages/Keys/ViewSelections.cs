using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Keys;

public static class ViewSelections
{
    public const int Capacity = 4096;
    public const int PerUserCapacity = 64;
    private const int MaxValueLength = 256;
    private const int MaxProjectIdLength = 64;

    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, LinkedListNode<Entry>> Values = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, LinkedList<Entry>> ByUser = new(StringComparer.Ordinal);
    private static readonly LinkedList<Entry> Recency = new();

    public static string? Get(DashboardTabScope scope, string name)
    {
        if (Key(scope, name) is not { } key)
        {
            return null;
        }

        lock (Gate)
        {
            if (!Values.TryGetValue(key, out var node))
            {
                return null;
            }

            Touch(node);
            return node.Value.Value;
        }
    }

    public static void Set(DashboardTabScope scope, string name, string? value)
    {
        if (Key(scope, name) is not { } key)
        {
            return;
        }

        lock (Gate)
        {
            if (Values.TryGetValue(key, out var existing))
            {
                Remove(existing);
            }

            if (value is not { Length: > 0 and <= MaxValueLength })
            {
                return;
            }

            var userId = scope.User.Id;
            if (ByUser.TryGetValue(userId, out var owned))
            {
                while (owned.Count >= PerUserCapacity && owned.First is { } oldestOwned)
                {
                    Remove(oldestOwned.Value.Global);
                }
            }

            while (Values.Count >= Capacity && Recency.First is { } oldest)
            {
                Remove(oldest);
            }

            var entry = new Entry(key, userId, value);
            var global = Recency.AddLast(entry);
            entry.Global = global;
            if (!ByUser.TryGetValue(userId, out var list))
            {
                list = new LinkedList<Entry>();
                ByUser[userId] = list;
            }

            entry.Owned = list.AddLast(entry);
            Values[key] = global;
        }
    }

    public static string? Resolve(HttpContext context, DashboardTabScope scope, string name)
    {
        var requested = DashboardUrls.Query(context, name).Trim();
        if (requested.Length > 0)
        {
            Set(scope, name, requested);
            return requested;
        }

        return Get(scope, name);
    }

    private static void Touch(LinkedListNode<Entry> node)
    {
        Recency.Remove(node);
        Recency.AddLast(node);
        if (node.Value.Owned is { List: { } owned } ownedNode)
        {
            owned.Remove(ownedNode);
            owned.AddLast(ownedNode);
        }
    }

    private static void Remove(LinkedListNode<Entry> node)
    {
        var entry = node.Value;
        Recency.Remove(node);
        Values.Remove(entry.Key);
        if (entry.Owned is { List: { } owned } ownedNode)
        {
            owned.Remove(ownedNode);
            if (owned.Count == 0)
            {
                ByUser.Remove(entry.UserId);
            }
        }
    }

    private static string? Key(DashboardTabScope scope, string name)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var projectId = scope.ProjectId ?? string.Empty;
        if (scope.User.Id is not { Length: > 0 } userId || !IsValidProjectId(projectId))
        {
            return null;
        }

        return string.Join('\n', userId, projectId, scope.Tab.Key, name);
    }

    private static bool IsValidProjectId(string projectId) =>
        projectId.Length <= MaxProjectIdLength && projectId.All(static c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    private sealed class Entry(string key, string userId, string value)
    {
        public string Key { get; } = key;

        public string UserId { get; } = userId;

        public string Value { get; } = value;

        public LinkedListNode<Entry> Global { get; set; } = default!;

        public LinkedListNode<Entry>? Owned { get; set; }
    }
}
