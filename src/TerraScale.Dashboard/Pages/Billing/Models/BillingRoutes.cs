using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Billing.Models;

public static class BillingRoutes
{
    public const string Key = "billing";
    public const string FreeSlug = "free";
    public const string CheckoutQuery = "checkout";
    public const string CheckoutSuccess = "success";
    public const string CheckoutCanceled = "canceled";

    private static readonly HashSet<string> Collections = new(StringComparer.Ordinal)
    {
        "subscriptions",
        "plans",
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
        ["unpaid"] = DashboardTones.Danger,
        ["canceled"] = DashboardTones.Danger,
        ["incomplete_expired"] = DashboardTones.Danger,
    };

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

    public static Uri BillingPageUri(Uri? requestBase, Uri publicUri, string? projectId, string? checkout)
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
        return new Uri(requestBase ?? publicUri, path);
    }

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

    public static bool IsNotConfigured(DashboardError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return error.Code is ApiErrorCodes.BillingNotConfigured or ApiErrorCodes.PlanNotPurchasable or "no_billing_customer";
    }
}
