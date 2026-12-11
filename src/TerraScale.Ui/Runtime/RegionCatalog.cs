using System.Collections.Frozen;

namespace TerraScale.Ui.Runtime;

public sealed record RegionMeta(
    string Code,
    string Name,
    string Country,
    string? FlagPath,
    double MapX,
    double MapY);

public static class RegionCatalog
{
    private static readonly string[] HashTones =
    [
        "violet",
        "blue",
        "cyan",
        "teal",
        "amber",
        "pink",
        "emerald",
        "orange",
        "fuchsia",
        "indigo",
    ];

    private static readonly FrozenDictionary<string, RegionMeta> Known = new Dictionary<string, RegionMeta>(StringComparer.OrdinalIgnoreCase)
    {
        ["gru"] = new("gru", "São Paulo", "Brazil", "assets/flags/br.svg", 42.0, 44.0),
        ["fra"] = new("fra", "Frankfurt", "Germany", "assets/flags/de.svg", 62.5, 15.59),
        ["sjc"] = new("sjc", "San Francisco Bay Area", "United States", "assets/flags/us.svg", 17.5, 20.6),
        ["sfo"] = new("sfo", "San Francisco", "United States", "assets/flags/us.svg", 16.0, 24.2),
        ["iad"] = new("iad", "Virginia", "United States", "assets/flags/us.svg", 27.8, 24.0),
        ["ewr"] = new("ewr", "New York", "United States", "assets/flags/us.svg", 29.5, 22.8),
        ["lhr"] = new("lhr", "London", "United Kingdom", null, 55.2, 18.2),
        ["sin"] = new("sin", "Singapore", "Singapore", null, 93.0, 35.5),
        ["nrt"] = new("nrt", "Tokyo", "Japan", null, 104.2, 24.5),
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<RegionMeta> DefaultRegions { get; } =
    [
        Known["gru"],
        Known["fra"],
        Known["sjc"],
    ];

    public static RegionMeta Resolve(string? code)
    {
        var normalized = (code ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized.Length > 0 && Known.TryGetValue(normalized, out var meta))
        {
            return meta;
        }

        if (normalized.Length == 0)
        {
            return new("local", "Local Node", "Local", null, 50.0, 28.0);
        }

        return new(normalized, normalized.ToUpperInvariant(), "Region", null, 50.0, 28.0);
    }

    public static bool HasKnownCoordinates(string? code) =>
        code is { Length: > 0 } && Known.ContainsKey(code.Trim());

    public static string ToneFor(string? value)
    {
        var text = value ?? string.Empty;
        uint hash = 2166136261u;
        for (var i = 0; i < text.Length; i++)
        {
            hash ^= text[i];
            hash *= 16777619u;
        }

        return HashTones[hash % (uint)HashTones.Length];
    }

    public static string InitialOf(string? value)
    {
        if (value is not { Length: > 0 })
        {
            return "?";
        }

        var trimmed = value.Trim();
        if (trimmed.Length == 0)
        {
            return "?";
        }

        var parts = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length >= 2)
        {
            return string.Create(2, (parts[0][0], parts[1][0]), static (span, pair) =>
            {
                span[0] = char.ToUpperInvariant(pair.Item1);
                span[1] = char.ToUpperInvariant(pair.Item2);
            });
        }

        return char.ToUpperInvariant(trimmed[0]).ToString();
    }
}
