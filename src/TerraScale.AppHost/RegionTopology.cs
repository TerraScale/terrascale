namespace TerraScale.AppHost;

internal sealed record RegionSpec(string Node, string Region, string City);

internal sealed record RegionNode(RegionSpec Spec, int ApiPort, string DataDirectory)
{
    public string Node => Spec.Node;

    public string Region => Spec.Region;

    public Uri ApiUrl => new($"http://127.0.0.1:{ApiPort}");
}

internal sealed record WanRoute(string FromNode, string ToNode, int ListenPort, int TargetPort, TimeSpan OneWay);

internal static class RegionTopology
{
    public static readonly IReadOnlyList<RegionSpec> Specs =
    [
        new("gru-1", "gru", "São Paulo"),
        new("fra-1", "fra", "Frankfurt"),
        new("sjc-1", "sjc", "San Jose"),
        new("iad-1", "iad", "Ashburn"),
    ];

    public static readonly TimeSpan Jitter = TimeSpan.FromMilliseconds(4);

    public static TimeSpan OneWay(string fromRegion, string toRegion) => (fromRegion, toRegion) switch
    {
        ("gru", "fra") or ("fra", "gru") => TimeSpan.FromMilliseconds(90),
        ("gru", "sjc") or ("sjc", "gru") => TimeSpan.FromMilliseconds(82),
        ("fra", "sjc") or ("sjc", "fra") => TimeSpan.FromMilliseconds(70),
        ("gru", "iad") or ("iad", "gru") => TimeSpan.FromMilliseconds(60),
        ("fra", "iad") or ("iad", "fra") => TimeSpan.FromMilliseconds(45),
        ("sjc", "iad") or ("iad", "sjc") => TimeSpan.FromMilliseconds(33),
        _ => TimeSpan.Zero,
    };
}
