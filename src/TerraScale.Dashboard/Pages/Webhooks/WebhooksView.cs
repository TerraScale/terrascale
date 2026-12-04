using TerraScale.Dashboard.Pages.Keys;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Webhooks;

public sealed record WebhookDeliveriesModel(
    string ProjectId,
    WebhookInfo? Webhook,
    IReadOnlyList<WebhookDeliveryInfo> Deliveries,
    DashboardError? Error)
{
    public string RefreshUrl => ConsoleActions.Url(WebhooksView.Key, "deliveries", ProjectId, (WebhooksView.WebhookQuery, Webhook?.Id));

    public int Delivered => Deliveries.Count(static delivery => delivery.Status == WebhooksView.Delivered);

    public int Failed => Deliveries.Count(static delivery => delivery.Status == WebhooksView.FailedStatus);
}

public sealed record WebhooksTabModel(
    string ProjectId,
    IReadOnlyList<WebhookInfo> Webhooks,
    DashboardError? Error,
    WebhookDeliveriesModel Deliveries,
    string LiveLabel)
{
    public string CreateUrl => ConsoleActions.Url(WebhooksView.Key, "create", ProjectId);

    public string ToggleUrl => ConsoleActions.Url(WebhooksView.Key, "toggle", ProjectId);

    public string TestUrl => ConsoleActions.Url(WebhooksView.Key, "test", ProjectId);

    public string DeleteUrl => ConsoleActions.Url(WebhooksView.Key, "delete", ProjectId);

    public string DeliveriesUrl(string webhookId) => ConsoleActions.Url(WebhooksView.Key, "deliveries", ProjectId, (WebhooksView.WebhookQuery, webhookId));

    public int EnabledCount => Webhooks.Count(static webhook => webhook.Enabled);

    public bool IsSelected(WebhookInfo webhook) => string.Equals(Deliveries.Webhook?.Id, webhook?.Id, StringComparison.Ordinal);
}

public static class WebhooksView
{
    public const string Key = "webhooks";
    public const string WebhookQuery = "webhookId";
    public const string DeliveriesId = "webhook-deliveries";
    public const string DeliveriesSelector = "#webhook-deliveries";
    public const string Delivered = "delivered";
    public const string FailedStatus = "failed";
    public const int DeliveryLimit = 25;

    public static readonly IReadOnlyList<string> Events =
    [
        "document.created",
        "document.updated",
        "document.deleted",
        "file.uploaded",
        "file.deleted",
        "backup.completed",
        "billing.updated",
    ];

    private static readonly HashSet<string> Kinds = new(StringComparer.Ordinal)
    {
        DashboardLiveKinds.DocumentInsert,
        DashboardLiveKinds.DocumentUpdate,
        DashboardLiveKinds.DocumentDelete,
        DashboardLiveKinds.FileUploaded,
        DashboardLiveKinds.FileDeleted,
        DashboardLiveKinds.BackupCompleted,
        DashboardLiveKinds.BillingUpdated,
        DashboardLiveKinds.ProjectDeleted,
    };

    private static readonly HashSet<string> Collections = new(StringComparer.Ordinal) { "webhooks", "webhook_deliveries", "projects" };

    private static readonly Dictionary<string, string> StatusTones = new(StringComparer.Ordinal)
    {
        [Delivered] = DashboardTones.Ok,
        ["pending"] = DashboardTones.Info,
        ["retrying"] = DashboardTones.Warn,
        [FailedStatus] = DashboardTones.Danger,
    };

    public static bool Relevant(DashboardLiveEvent live)
    {
        ArgumentNullException.ThrowIfNull(live);
        return Kinds.Contains(live.Kind)
            || (string.Equals(live.Kind, DashboardLiveKinds.SystemChange, StringComparison.Ordinal)
                && live.Collection is { } collection
                && Collections.Contains(collection));
    }

    public static string StatusTone(string status) => StatusTones.TryGetValue(status, out var tone) ? tone : DashboardTones.Muted;

    public static void Select(DashboardTabScope scope, string? webhookId) => ViewSelections.Set(scope, WebhookQuery, webhookId);

    public static void Remember(HttpContext context, DashboardTabScope scope)
    {
        if (DashboardUrls.Query(context, WebhookQuery) is { Length: > 0 } webhookId)
        {
            Select(scope, webhookId);
        }
    }

    public static DatastarResponse Fragment(DashboardTabScope scope, DateTimeOffset now) =>
        DatastarResults.Stream((writer, cancellationToken) => RenderAsync(writer, scope, null, now, cancellationToken));

    public static async ValueTask RenderAsync(
        DatastarWriter writer,
        DashboardTabScope scope,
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
        var selectedId = ViewSelections.Get(scope, WebhookQuery);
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
