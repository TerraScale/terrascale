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
    public string RefreshUrl => WebhooksRoutes.FragmentUrl(ProjectId, Webhook?.Id, Before);

    public string RedeliverUrl => WebhooksRoutes.ActionUrl("redeliver", ProjectId, Webhook?.Id, Before);

    public bool IsNewestPage => Before is null;

    public bool LinkExpired => !IsNewestPage && Deliveries.Count == 0 && Error is null;

    public string PageUrl(string? before) => WebhooksRoutes.PageUrl(ProjectId, Webhook?.Id, before);

    public string PageFragmentUrl(string? before) => WebhooksRoutes.FragmentUrl(ProjectId, Webhook?.Id, before);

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

    public string CreateUrl => ActionUrl("create");

    public string Busy(string action, params ReadOnlySpan<string?> keys) =>
        DashboardBusy.Signal([WebhooksRoutes.Key, ProjectId, action, .. keys]);

    public string DeliveriesFragmentUrl(string webhookId) => WebhooksRoutes.FragmentUrl(ProjectId, webhookId);

    public string UpdateUrl => ActionUrl("update");

    public string ToggleUrl => ActionUrl("toggle");

    public string TestUrl => ActionUrl("test");

    public string RotateUrl => ActionUrl("rotate-secret");

    public string DeleteUrl => ActionUrl("delete");

    public string DeliveriesUrl(string webhookId) => WebhooksRoutes.PageUrl(ProjectId, webhookId);

    public int EnabledCount => Webhooks.Count(static webhook => webhook.Enabled);

    public bool IsSelected(WebhookInfo webhook) => string.Equals(SelectedId, webhook?.Id, StringComparison.Ordinal);

    private string ActionUrl(string action) => WebhooksRoutes.ActionUrl(action, ProjectId, SelectedId, Deliveries.Before);
}
