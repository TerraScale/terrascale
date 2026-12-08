namespace TerraScale.Dashboard.Runtime;

public static class DashboardSelection
{
    public static string? RequestedOrFirst<T>(IReadOnlyList<T> items, string requested, Func<T, string> name)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(name);
        foreach (var item in items)
        {
            if (string.Equals(name(item), requested, StringComparison.Ordinal))
            {
                return requested;
            }
        }

        return items.Count > 0 ? name(items[0]) : null;
    }
}
