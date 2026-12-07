using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Webhooks.Models;

public sealed record WebhookDeliveriesModel(
    string ProjectId,
    WebhookInfo? Webhook,
    IReadOnlyList<WebhookDeliveryInfo> Deliveries,
    DashboardError? Error)
{
    public string RefreshUrl => WebhooksRoutes.FragmentUrl(ProjectId, Webhook?.Id);

    public string RedeliverUrl => WebhooksRoutes.ActionUrl("redeliver", ProjectId, Webhook?.Id);

    public string Busy(string action, params ReadOnlySpan<string?> keys) =>
        DashboardBusy.Signal([WebhooksRoutes.Key, ProjectId, action, .. keys]);

    public int Delivered => Deliveries.Count(static delivery => delivery.Status == WebhookDeliveryStatuses.Delivered);

    public int Failed => Deliveries.Count(static delivery => delivery.Status == WebhookDeliveryStatuses.Failed);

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
    private string? SelectedId => Deliveries.Webhook?.Id;

    public string CreateUrl => WebhooksRoutes.ActionUrl("create", ProjectId, SelectedId);

    public string Busy(string action, params ReadOnlySpan<string?> keys) =>
        DashboardBusy.Signal([WebhooksRoutes.Key, ProjectId, action, .. keys]);

    public string DeliveriesFragmentUrl(string webhookId) => WebhooksRoutes.FragmentUrl(ProjectId, webhookId);

    public string UpdateUrl => WebhooksRoutes.ActionUrl("update", ProjectId, SelectedId);

    public string ToggleUrl => WebhooksRoutes.ActionUrl("toggle", ProjectId, SelectedId);

    public string TestUrl => WebhooksRoutes.ActionUrl("test", ProjectId, SelectedId);

    public string RotateUrl => WebhooksRoutes.ActionUrl("rotate-secret", ProjectId, SelectedId);

    public string DeleteUrl => WebhooksRoutes.ActionUrl("delete", ProjectId, SelectedId);

    public string DeliveriesUrl(string webhookId) => WebhooksRoutes.PageUrl(ProjectId, webhookId);

    public int EnabledCount => Webhooks.Count(static webhook => webhook.Enabled);

    public bool IsSelected(WebhookInfo webhook) => string.Equals(SelectedId, webhook?.Id, StringComparison.Ordinal);
}
