using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Keys;

public static class ViewSelections
{
    private const int Capacity = 4096;
    private const int MaxValueLength = 256;

    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, string> Values = new(StringComparer.Ordinal);

    public static string? Get(DashboardTabScope scope, string name)
    {
        var key = Key(scope, name);
        lock (Gate)
        {
            return Values.TryGetValue(key, out var value) ? value : null;
        }
    }

    public static void Set(DashboardTabScope scope, string name, string? value)
    {
        var key = Key(scope, name);
        lock (Gate)
        {
            if (value is not { Length: > 0 and <= MaxValueLength })
            {
                Values.Remove(key);
                return;
            }

            if (Values.Count >= Capacity && !Values.ContainsKey(key))
            {
                Values.Clear();
            }

            Values[key] = value;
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

    private static string Key(DashboardTabScope scope, string name)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return string.Join('\n', scope.User.Id, scope.ProjectId ?? string.Empty, scope.Tab.Key, name);
    }
}
