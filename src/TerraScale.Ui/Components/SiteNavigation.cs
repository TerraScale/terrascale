using TerraScale.Ui.Runtime;

namespace TerraScale.Ui.Components;

public sealed record SiteLink(string Label, string Href);

public sealed record SiteLinkGroup(string Heading, IReadOnlyList<SiteLink> Links);

public static class SiteNavigation
{
    public static IReadOnlyList<SiteLink> Header { get; } =
    [
        new("Regions", "/#regions"),
        new("Database", "/#data"),
        new("Auth", "/#auth"),
        new("SDKs", "/#sdks"),
        new("Plans", "/#pricing"),
        new("Docs", DashboardUrls.Docs),
    ];

    public static IReadOnlyList<SiteLinkGroup> Footer { get; } =
    [
        new("Product",
        [
            new("Regions", "/#regions"),
            new("Database", "/#data"),
            new("Auth", "/#auth"),
            new("Live queries", "/#live"),
            new("SDKs", "/#sdks"),
            new("Plans", "/#pricing"),
        ]),
        new("Developers",
        [
            new("Documentation", DashboardUrls.Docs),
            new("Quickstart", DashboardUrls.Docs + "/quickstart"),
            new("API reference", DashboardUrls.ApiDocs),
            new("OpenAPI schema", DashboardUrls.OpenApi),
            new("Region health", DashboardUrls.RegionHealth),
        ]),
        new("Account",
        [
            new("Open console", DashboardUrls.AppHome),
            new("Sign in", DashboardUrls.Login),
            new("Create free account", DashboardUrls.Register),
            new("Support", DashboardUrls.Support),
        ]),
        new("Company",
        [
            new("Status page", DashboardUrls.Status),
            new("Security", DashboardUrls.Security),
            new("Privacy", DashboardUrls.Privacy),
            new("Terms", DashboardUrls.Terms),
        ]),
    ];

    public static string OnLanding(string href) => href.StartsWith("/#", StringComparison.Ordinal) ? href[1..] : href;
}
