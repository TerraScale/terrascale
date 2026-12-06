using TerraScale.Dashboard.Pages.Keys;
using TerraScale.Dashboard.Pages.Projects;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Webhooks;

public sealed record WebhookDeliveriesModel(
    string ProjectId,
    WebhookInfo? Webhook,
    IReadOnlyList<WebhookDeliveryInfo> Deliveries,
    DashboardError? Error)
{
    public string RefreshUrl => WebhooksView.FragmentUrl(ProjectId, Webhook?.Id);

    public string RedeliverUrl => WebhooksView.ActionUrl("redeliver", ProjectId, Webhook?.Id);

    public string Busy(string action, params ReadOnlySpan<string?> keys) =>
        DashboardBusy.Signal([WebhooksView.Key, ProjectId, action, .. keys]);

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

    public string CreateUrl => WebhooksView.ActionUrl("create", ProjectId, SelectedId);

    public string Busy(string action, params ReadOnlySpan<string?> keys) =>
        DashboardBusy.Signal([WebhooksView.Key, ProjectId, action, .. keys]);

    public string DeliveriesFragmentUrl(string webhookId) => WebhooksView.FragmentUrl(ProjectId, webhookId);

    public string UpdateUrl => WebhooksView.ActionUrl("update", ProjectId, SelectedId);

    public string ToggleUrl => WebhooksView.ActionUrl("toggle", ProjectId, SelectedId);

    public string TestUrl => WebhooksView.ActionUrl("test", ProjectId, SelectedId);

    public string RotateUrl => WebhooksView.ActionUrl("rotate-secret", ProjectId, SelectedId);

    public string DeleteUrl => WebhooksView.ActionUrl("delete", ProjectId, SelectedId);

    public string DeliveriesUrl(string webhookId) => WebhooksView.PageUrl(ProjectId, webhookId);

    public int EnabledCount => Webhooks.Count(static webhook => webhook.Enabled);

    public bool IsSelected(WebhookInfo webhook) => string.Equals(SelectedId, webhook?.Id, StringComparison.Ordinal);
}

public static class WebhooksView
{
    public const string Key = "webhooks";
    public const string WebhookQuery = "webhookId";
    public const string CreateFormId = "webhooks-create-form";
    public const int DeliveryLimit = 25;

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

    private static readonly HashSet<string> Collections = new(StringComparer.Ordinal) { "webhooks", "webhook_deliveries", "projects" };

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

    public static string PageUrl(string projectId, string? webhookId) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.PageUrl(Key, projectId), (WebhookQuery, webhookId));

    public static string FragmentUrl(string projectId, string? webhookId) =>
        ConsoleActions.Url("tabs", Key, projectId, (WebhookQuery, webhookId));

    public static string ActionUrl(string action, string projectId, string? webhookId) =>
        ConsoleActions.Url(Key, action, projectId, (WebhookQuery, webhookId));

    public static string? SelectedOf(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return DashboardUrls.Query(context, WebhookQuery) is { Length: > 0 } selected ? selected : null;
    }

    public static DatastarResponse Fragment(DashboardTabScope scope, string? selectedId, DateTimeOffset now) =>
        DatastarResults.Stream((writer, cancellationToken) => RenderAsync(writer, scope, selectedId, null, now, cancellationToken));

    public static async ValueTask RenderAsync(
        DatastarWriter writer,
        DashboardTabScope scope,
        string? selectedId,
        DashboardLiveEvent? trigger,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            await ConsoleActions.PatchNoProjectAsync(writer, scope.Tab, cancellationToken);
            return;
        }

        var client = scope.Client.Webhooks(projectId);
        var (webhooks, error) = WebhooksOf(await client.ListAsync(cancellationToken));
        var selected = webhooks.FirstOrDefault(webhook => string.Equals(webhook.Id, selectedId, StringComparison.Ordinal))
            ?? (webhooks.Count > 0 ? webhooks[0] : null);
        var deliveries = await LoadDeliveriesAsync(client, projectId, selected, cancellationToken);
        var model = new WebhooksTabModel(projectId, webhooks, error, deliveries, ConsoleActions.LiveLabel(trigger, now));
        await DashboardResponses.PatchTabAsync<WebhooksTab>(writer, DashboardResponses.Parameters((nameof(WebhooksTab.Model), model)), cancellationToken);
    }

    public static async ValueTask<WebhookDeliveriesModel> LoadDeliveriesAsync(
        WebhooksClient client,
        string projectId,
        WebhookInfo? webhook,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (webhook is null)
        {
            return new WebhookDeliveriesModel(projectId, null, [], null);
        }

        return await client.ListDeliveriesAsync(webhook.Id, DeliveryLimit, cancellationToken) switch
        {
            IReadOnlyList<WebhookDeliveryInfo> items => new WebhookDeliveriesModel(projectId, webhook, [.. items.OrderByDescending(static delivery => delivery.CreatedAt)], null),
            ApiFailure failure => new WebhookDeliveriesModel(projectId, webhook, [], DashboardErrorMapper.Map(failure)),
        };
    }

    private static (IReadOnlyList<WebhookInfo> Items, DashboardError? Error) WebhooksOf(ListWebhooksOutcome outcome) => outcome switch
    {
        IReadOnlyList<WebhookInfo> items => ([.. items.OrderByDescending(static webhook => webhook.CreatedAt)], null),
        ApiFailure failure => ([], DashboardErrorMapper.Map(failure)),
    };
}
