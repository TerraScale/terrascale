using System.Globalization;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Webhooks.Models;

public static class WebhooksRoutes
{
    public const string Key = "webhooks";
    public const string WebhookQuery = "webhookId";
    public const string BeforeQuery = "deliveriesBefore";

    private const int DeliveryIdLength = 26;

    private const string DeliveryIdAlphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    public const string CreateFormId = "webhooks-create-form";
    public const int DeliveryLimit = 50;

    public static readonly IReadOnlyList<string> Events =
    [
        WebhookEventTypes.DocumentCreated,
        WebhookEventTypes.DocumentUpdated,
        WebhookEventTypes.DocumentDeleted,
        WebhookEventTypes.FileUploaded,
        WebhookEventTypes.FileDeleted,
        WebhookEventTypes.BackupCompleted,
        WebhookEventTypes.BackupFailed,
        WebhookEventTypes.BackupRestored,
        WebhookEventTypes.BackupDeleted,
        WebhookEventTypes.DatabaseCreated,
        WebhookEventTypes.DatabaseDeleted,
        WebhookEventTypes.CollectionCreated,
        WebhookEventTypes.CollectionDeleted,
        WebhookEventTypes.ProjectDeleted,
        WebhookEventTypes.BillingUpdated,
    ];

    private static readonly HashSet<string> Collections = new(StringComparer.Ordinal) { "project_members", "webhooks", "webhook_deliveries", "projects" };

    private static readonly Dictionary<string, string> StatusTones = new(StringComparer.Ordinal)
    {
        [WebhookDeliveryStatuses.Delivered] = DashboardTones.Ok,
        [WebhookDeliveryStatuses.Pending] = DashboardTones.Info,
        [WebhookDeliveryStatuses.Retrying] = DashboardTones.Warn,
        [WebhookDeliveryStatuses.Failed] = DashboardTones.Danger,
    };

    public static bool Relevant(DashboardLiveEvent live)
    {
        ArgumentNullException.ThrowIfNull(live);
        return string.Equals(live.Kind, DashboardLiveKinds.ProjectDeleted, StringComparison.Ordinal)
            || (string.Equals(live.Kind, DashboardLiveKinds.SystemChange, StringComparison.Ordinal)
                && live.Collection is { } collection
                && Collections.Contains(collection));
    }

    public static string StatusTone(string status) => StatusTones.TryGetValue(status, out var tone) ? tone : DashboardTones.Muted;

    public static string? SelectedOf(WorkspaceView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        return view[WebhookQuery] is { Length: > 0 } selected ? selected : null;
    }

    public static string? BeforeOf(WorkspaceView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        return view[BeforeQuery] is { Length: DeliveryIdLength } before && before.All(DeliveryIdAlphabet.Contains) ? before : null;
    }

    public static string PageUrl(string projectId, string? webhookId, string? before = null) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.PageUrl(Key, projectId), (WebhookQuery, webhookId), (BeforeQuery, before)) + "#webhook-deliveries";

    public static string FragmentUrl(string projectId, string? webhookId, string? before = null) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.FragmentUrl(Key, projectId), (WebhookQuery, webhookId), (BeforeQuery, before));

    public static string ActionUrl(string action, string projectId, string? webhookId, string? before) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.ActionUrl(Key, action, projectId), (WebhookQuery, webhookId), (BeforeQuery, before));

    public static string NextAttemptText(WebhookDeliveryInfo delivery)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        return delivery.NextAttemptAt is { } next && delivery.Status is WebhookDeliveryStatuses.Pending or WebhookDeliveryStatuses.Retrying
            ? DashboardFormat.Date(next)
            : "—";
    }

    public static string HostLabel(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Host.Length > 0 ? uri.Host : "Selected endpoint";

    public static string DescribeDelivery(WebhookDeliveryInfo delivery)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        var code = delivery.LastStatusCode is { } status ? $"HTTP {status.ToString(CultureInfo.InvariantCulture)}" : "no HTTP response";
        var duration = delivery.LastDurationMs is { } ms ? $" in {ms.ToString(CultureInfo.InvariantCulture)} ms" : string.Empty;
        return $"Attempt {delivery.AttemptCount.ToString(CultureInfo.InvariantCulture)}/{delivery.MaxAttempts.ToString(CultureInfo.InvariantCulture)}: {code}{duration}";
    }
}
