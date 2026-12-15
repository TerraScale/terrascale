using System.Buffers;
using System.Diagnostics.CodeAnalysis;

namespace TerraScale.Hosting;

public static class AppQueues
{
    public const string PathPrefix = "/_queues/";
    private static readonly SearchValues<char> NameChars =
        SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_:-");

    public static bool IsName([NotNullWhen(true)] string? value) =>
        value is { Length: >= 1 and <= 96 } && !value.AsSpan().ContainsAnyExcept(NameChars);

    public static bool IsValid(IReadOnlyList<string>? queues, AppDatabase? database) =>
        queues is null || database is { ReadOnly: false } && !AppPersonalDatabase.IsSelector(database.Name) && IsList(queues);

    public static bool IsList(IReadOnlyList<string> queues)
    {
        if (queues.Count is < 1 or > HostingLimits.MaxQueues)
        {
            return false;
        }
        for (var i = 0; i < queues.Count; i++)
        {
            if (!IsName(queues[i]) || i > 0 && string.CompareOrdinal(queues[i - 1], queues[i]) >= 0)
            {
                return false;
            }
        }
        return true;
    }

    public static IReadOnlyList<string>? Normalize(IReadOnlyList<string>? queues) =>
        queues is null or { Count: 0 } ? null : queues.Order(StringComparer.Ordinal).ToArray();

    public static bool Same(IReadOnlyList<string>? left, IReadOnlyList<string>? right) =>
        (left ?? []).SequenceEqual(right ?? [], StringComparer.Ordinal);

    public static bool Consumes(AppRelease release, string queue) =>
        release is { Database.ReadOnly: false, Queues: { } queues } && queues.Contains(queue, StringComparer.Ordinal);
}
