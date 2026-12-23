using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Billing.Models;

public static class BillingRoutes
{
    public const string Key = "billing";
    public const string UsageKey = "usage";
    public const string FreeSlug = "free";
    public const string PlatformSlug = "platform";
    public const string CheckoutQuery = "checkout";
    public const string CheckoutSuccess = "success";
    public const string CheckoutCanceled = "canceled";
    public const string AccountKey = "account";
    public const string ActiveStatus = "active";
    public const string StripeMissing = "Billing is unavailable right now. Your plan and limits are unchanged. Try again later or contact support for plan or payment changes.";

    private static readonly HashSet<string> Collections = new(StringComparer.Ordinal)
    {
        "subscriptions",
        "plans",
        "project_plan_overrides",
        "projects",
        "databases",
        "buckets",
        "objects",
        "api_keys",
    };

    private static readonly HashSet<string> Kinds = new(StringComparer.Ordinal)
    {
        DashboardLiveKinds.BillingUpdated,
        DashboardLiveKinds.MetricsFlushed,
        DashboardLiveKinds.FileUploaded,
        DashboardLiveKinds.FileDeleted,
        DashboardLiveKinds.DatabaseDeleted,
        DashboardLiveKinds.ProjectDeleted,
    };

    private static readonly Dictionary<string, string> StatusTones = new(StringComparer.OrdinalIgnoreCase)
    {
        ["active"] = DashboardTones.Ok,
        ["trialing"] = DashboardTones.Info,
        ["past_due"] = DashboardTones.Warn,
        ["incomplete"] = DashboardTones.Warn,
        ["paused"] = DashboardTones.Warn,
        ["unpaid"] = DashboardTones.Danger,
        ["canceled"] = DashboardTones.Danger,
        ["incomplete_expired"] = DashboardTones.Danger,
    };

    private static readonly Dictionary<string, string> StatusTexts = new(StringComparer.OrdinalIgnoreCase)
    {
        ["active"] = "Active",
        ["trialing"] = "Trial",
        ["past_due"] = "Payment failed",
        ["unpaid"] = "Payment failed",
        ["incomplete"] = "Payment not finished",
        ["paused"] = "Paused",
        ["canceled"] = "Canceled",
        ["incomplete_expired"] = "Expired",
    };

    public static bool GrantsPlan(string status) => status is ActiveStatus or "trialing" or "past_due";

    public static bool IsPaymentPending(string status) => string.Equals(status, "incomplete", StringComparison.Ordinal);

    public static bool IsPastDue(string status) => status is "past_due" or "unpaid" or "incomplete";

    public static string StatusText(string status) => StatusTexts.TryGetValue(status, out var text) ? text : status;

    public static string Title(string slug) =>
        slug is { Length: > 0 } ? string.Concat(char.ToUpperInvariant(slug[0]).ToString(), slug[1..]) : slug;

    public static bool Relevant(DashboardLiveEvent live)
    {
        ArgumentNullException.ThrowIfNull(live);
        return Kinds.Contains(live.Kind)
            || (string.Equals(live.Kind, DashboardLiveKinds.SystemChange, StringComparison.Ordinal)
                && live.Collection is { } collection
                && Collections.Contains(collection));
    }

    public static string? CheckoutOf(string? requested) =>
        requested is CheckoutSuccess or CheckoutCanceled ? requested : null;

    public static Uri ReturnBase(Uri publicUri, string? requestHost)
    {
        ArgumentNullException.ThrowIfNull(publicUri);
        var host = requestHost is { Length: > 0 } requested
            && !string.Equals(requested, publicUri.Host, StringComparison.OrdinalIgnoreCase)
            && IsLoopbackHost(requested)
            && IsLoopbackHost(publicUri.Host)
                ? requested
                : publicUri.Host;
        return new UriBuilder(publicUri.Scheme, host, publicUri.IsDefaultPort ? -1 : publicUri.Port, "/").Uri;
    }

    public static Uri BillingPageUri(Uri publicUri, string? requestHost, string? projectId, string? checkout)
    {
        ArgumentNullException.ThrowIfNull(publicUri);
        var query = new List<string>(2);
        if (checkout is { Length: > 0 })
        {
            query.Add($"{CheckoutQuery}={Uri.EscapeDataString(checkout)}");
        }

        if (projectId is { Length: > 0 })
        {
            query.Add($"{DashboardTabScopes.ProjectQuery}={Uri.EscapeDataString(projectId)}");
        }

        var path = query.Count > 0 ? $"/app/billing?{string.Join('&', query)}" : "/app/billing";
        return new Uri(ReturnBase(publicUri, requestHost), path);
    }

    public static string CheckoutUrl(string? projectId) => ConsoleActions.Url(Key, "checkout", projectId);

    public static string PortalUrl(string? projectId) => ConsoleActions.Url(Key, "portal", projectId);

    public static string ProjectPlanUrl(string? projectId) => ConsoleActions.Url(Key, ProjectPlanAction, projectId);

    public const string ProjectPlanAction = "project-plan";

    private static bool IsLoopbackHost(string host) =>
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
        || string.Equals(host, "127.0.0.1", StringComparison.Ordinal)
        || string.Equals(host, "[::1]", StringComparison.Ordinal);

    public static bool IsSafeRedirect(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && string.IsNullOrEmpty(uri.UserInfo)
        && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback));

    public static string Limit(long limit, Func<long, string> format)
    {
        ArgumentNullException.ThrowIfNull(format);
        return limit < 0 ? "Unlimited" : format(limit);
    }

    public static string StatusTone(string status) =>
        StatusTones.TryGetValue(status, out var tone) ? tone : DashboardTones.Muted;
}
