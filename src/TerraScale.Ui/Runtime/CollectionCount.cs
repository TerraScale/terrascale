namespace TerraScale.Ui.Runtime;

public readonly record struct CountUnknown;

public readonly record struct CountExact(long Value);

public readonly record struct CountFiltered(long Shown, long Total);

public readonly record struct CountPartial(long Shown);

public readonly union CollectionCount(CountUnknown, CountExact, CountFiltered, CountPartial);

public sealed record CountNoun(string Singular, string Plural)
{
    public string For(long value) => value == 1 ? Singular : Plural;
}

public static class CollectionCounts
{
    public static CollectionCount Unknown => new CountUnknown();

    public static CollectionCount Of(long value) => new CountExact(value);

    public static CollectionCount Of(long? value) => value is { } known ? new CountExact(known) : new CountUnknown();

    public static CollectionCount Known(long value, bool known) => known ? new CountExact(value) : new CountUnknown();

    public static CollectionCount Page(long shown, bool more) => more ? new CountPartial(shown) : new CountExact(shown);

    public static CollectionCount Matching(long shown, long total) => shown == total ? new CountExact(total) : new CountFiltered(shown, total);

    public static string Text(CollectionCount count) => count switch
    {
        CountUnknown => "—",
        CountExact exact => DashboardFormat.Count(exact.Value),
        CountFiltered filtered => $"{DashboardFormat.Count(filtered.Shown)} of {DashboardFormat.Count(filtered.Total)}",
        CountPartial partial => $"{DashboardFormat.Count(partial.Shown)}+",
    };

    public static string Label(CollectionCount count, CountNoun noun)
    {
        ArgumentNullException.ThrowIfNull(noun);
        return count switch
        {
            CountUnknown => $"Number of {noun.Plural} unavailable",
            CountExact exact => $"{DashboardFormat.Count(exact.Value)} {noun.For(exact.Value)}",
            CountFiltered filtered => $"{DashboardFormat.Count(filtered.Shown)} of {DashboardFormat.Count(filtered.Total)} {noun.Plural} match",
            CountPartial partial => $"First {DashboardFormat.Count(partial.Shown)} {noun.For(partial.Shown)}, more on the next page",
        };
    }

    public static string Summary(CollectionCount count, CountNoun noun)
    {
        ArgumentNullException.ThrowIfNull(noun);
        return count switch
        {
            CountUnknown => $"{noun.Plural[..1].ToUpperInvariant()}{noun.Plural[1..]} unavailable",
            CountExact exact => $"{DashboardFormat.Count(exact.Value)} {noun.For(exact.Value)}",
            CountFiltered filtered => $"{DashboardFormat.Count(filtered.Shown)} of {DashboardFormat.Count(filtered.Total)} {noun.Plural}",
            CountPartial partial => $"First {DashboardFormat.Count(partial.Shown)} {noun.For(partial.Shown)}",
        };
    }
}
