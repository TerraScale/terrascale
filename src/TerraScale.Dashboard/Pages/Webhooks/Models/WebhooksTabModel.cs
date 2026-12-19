using System.Text.Json;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Webhooks.Models;

public sealed record WebhookDeliveriesModel(
    string ProjectId,
    WebhookInfo? Webhook,
    IReadOnlyList<WebhookDeliveryInfo> Deliveries,
    string? Before,
    string? NextCursor,
    DashboardError? Error)
{
    public string? Database { get; init; }

    public string? Tenant { get; init; }

    public string RefreshUrl => WebhooksRoutes.FragmentUrl(ProjectId, Webhook?.Id, Before, Database, Tenant);

    public string RedeliverUrl => WebhooksRoutes.ActionUrl("redeliver", ProjectId, Webhook?.Id, Before, Database, Tenant);

    public bool IsNewestPage => Before is null;

    public bool LinkExpired => !IsNewestPage && Deliveries.Count == 0 && Error is null;

    public string PageUrl(string? before) => WebhooksRoutes.PageUrl(ProjectId, Webhook?.Id, before, Database, Tenant);

    public string PageFragmentUrl(string? before) => WebhooksRoutes.FragmentUrl(ProjectId, Webhook?.Id, before, Database, Tenant);

    public string Busy(string action, params ReadOnlySpan<string?> keys) =>
        DashboardBusy.Signal([WebhooksRoutes.Key, ProjectId, action, .. keys]);

    public int Delivered => Deliveries.Count(static delivery => delivery.Status == WebhookDeliveryStatuses.Delivered);

    public int Failed => Deliveries.Count(static delivery => delivery.Status == WebhookDeliveryStatuses.Failed);

    public int Retrying => Deliveries.Count(static delivery => delivery.Status == WebhookDeliveryStatuses.Retrying);

    public int Pending => Deliveries.Count(static delivery => delivery.Status == WebhookDeliveryStatuses.Pending);

    public string PagerSummary => IsNewestPage
        ? $"Showing {Deliveries.Count} newest deliveries"
        : $"Showing {Deliveries.Count} older deliveries";

    public static bool CanRedeliver(WebhookDeliveryInfo delivery) =>
        delivery.Status is WebhookDeliveryStatuses.Failed or WebhookDeliveryStatuses.Delivered;
}

public sealed record WebhooksTabModel(
    string ProjectId,
    IReadOnlyList<WebhookInfo> Webhooks,
    DashboardError? Error,
    WebhookDeliveriesModel Deliveries,
    string LiveLabel)
{
    public string? Database { get; init; }

    public string? Tenant { get; init; }

    public DatabaseInfo? Info { get; init; }

    public string? StorageTier { get; init; }

    public string? TenantDisplayName { get; init; }

    public DashboardError? DatabaseError { get; init; }

    public int ProjectWideCount { get; init; }

    public bool Scoped => Database is not null;

    public bool DatabaseResolved => Database is not null && Info is not null && DatabaseError is null;

    public string DatabaseLabel => Database is null ? "All databases" : TenantDisplayName is { } tenant ? $"{tenant} ({Database})" : Database;

    public IReadOnlyList<ScopePillOption> EventOptions => WebhooksRoutes.OptionsFor(Database);

    public string ProjectWebhooksUrl => DashboardTabs.PageUrl(WebhooksRoutes.Key, ProjectId);

    public string ScopedPageUrl => WebhooksRoutes.PageUrl(ProjectId, null, null, Database, Tenant);

    private string? SelectedId => Deliveries.Webhook?.Id;

    public WebhookInfo? SelectedWebhook => Deliveries.Webhook;

    public string CreateUrl => ActionUrl("create");

    public string Busy(string action, params ReadOnlySpan<string?> keys) =>
        DashboardBusy.Signal([WebhooksRoutes.Key, ProjectId, action, .. keys]);

    public string DeliveriesFragmentUrl(string webhookId) => WebhooksRoutes.FragmentUrl(ProjectId, webhookId, null, Database, Tenant);

    public string UpdateUrl => ActionUrl("update");

    public string ToggleUrl => ActionUrl("toggle");

    public string TestUrl => ActionUrl("test");

    public string RotateUrl => ActionUrl("rotate-secret");

    public string DeleteUrl => ActionUrl("delete");

    public string DeliveriesUrl(string webhookId) => WebhooksRoutes.PageUrl(ProjectId, webhookId, null, Database, Tenant);

    public int EnabledCount => Webhooks.Count(static webhook => webhook.Enabled);

    public int DisabledCount => Webhooks.Count - EnabledCount;

    public bool IsSelected(WebhookInfo webhook) => string.Equals(SelectedId, webhook?.Id, StringComparison.Ordinal);

    public int? KnownFailureCount(WebhookInfo webhook)
    {
        ArgumentNullException.ThrowIfNull(webhook);
        if (IsSelected(webhook))
        {
            return Deliveries.Failed;
        }

        if (webhook.Extra is not { Count: > 0 } extra)
        {
            return null;
        }

        if (TryReadCount(extra, "failedCount", out var failedCount)
            || TryReadCount(extra, "failed_count", out failedCount)
            || TryReadCount(extra, "failureCount", out failedCount)
            || TryReadCount(extra, "failure_count", out failedCount))
        {
            return failedCount;
        }

        return null;
    }

    private static bool TryReadCount(IDictionary<string, JsonElement> extra, string key, out int count)
    {
        if (extra.TryGetValue(key, out var element) && element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out count))
        {
            return true;
        }

        count = 0;
        return false;
    }

    private string ActionUrl(string action) => WebhooksRoutes.ActionUrl(action, ProjectId, SelectedId, Deliveries.Before, Database, Tenant);
}
