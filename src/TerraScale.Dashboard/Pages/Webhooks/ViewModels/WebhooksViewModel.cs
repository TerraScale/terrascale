using TerraScale.Dashboard.Pages.Webhooks.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Webhooks.ViewModels;

public sealed class WebhooksViewModel(TimeProvider timeProvider)
{
    public async ValueTask<WebhooksTabModel> LoadAsync(
        TerraScaleClient sdk,
        string projectId,
        string? selectedId,
        string? before,
        string? database,
        string? tenant,
        DashboardLiveEvent? trigger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        var client = sdk.Webhooks(projectId);
        var targetTask = database is null ? null : DatabaseTargets.ResolveAsync(sdk, projectId, database, tenant, cancellationToken);
        var listTask = client.ListAsync(cancellationToken);
        var speculativeDeliveriesTask = selectedId is { Length: > 0 }
            ? client.ListDeliveriesPageAsync(selectedId, WebhooksRoutes.DeliveryLimit, before, cancellationToken)
            : null;
        await Task.WhenAll(new Task?[] { targetTask, listTask, speculativeDeliveriesTask }.OfType<Task>());
        var (target, targetError) = targetTask is null ? (null, null) : TargetOf(await targetTask);
        var (all, error) = UnwrapList(await listTask);
        IReadOnlyList<WebhookInfo> webhooks = database is null
            ? all
            : [.. all.Where(webhook => string.Equals(webhook.Database, database, StringComparison.Ordinal))];
        var chosen = webhooks.FirstOrDefault(webhook => string.Equals(webhook.Id, selectedId, StringComparison.Ordinal));
        var selected = chosen ?? (webhooks.Count > 0 ? webhooks[0] : null);
        var deliveries = chosen is not null && speculativeDeliveriesTask is not null
            ? DeliveriesOf(projectId, chosen, before, await speculativeDeliveriesTask)
            : await LoadDeliveriesAsync(client, projectId, selected, chosen is null ? null : before, cancellationToken);
        var scopedTenant = target?.TenantId ?? tenant;
        return new WebhooksTabModel(projectId, webhooks, error, deliveries with { Database = database, Tenant = scopedTenant }, ConsoleActions.LiveLabel(trigger, timeProvider.GetUtcNow()))
        {
            Database = database,
            Tenant = scopedTenant,
            Info = target?.Info,
            TenantDisplayName = target?.TenantDisplayName,
            DatabaseError = targetError,
            ProjectWideCount = all.Count(static webhook => webhook.Enabled && webhook.Database is null && webhook.Events.Any(static name => WebhooksRoutes.DatabaseEvents.Contains(name, StringComparer.Ordinal))),
        };
    }

    public static async ValueTask<ConsoleCommandOutcome> CreateAsync(
        TerraScaleClient sdk,
        string projectId,
        CreateWebhookInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        if (!IsEndpointUrl(input.Url))
        {
            return new ConsoleInvalid("Check the endpoint URL", "Use a full https:// URL, without a user name, password or # part.");
        }

        if (input.Events.Count == 0)
        {
            return new ConsoleInvalid("Events required", "Subscribe to at least one event.");
        }

        if (input.Database is not null && !input.Events.All(name => WebhooksRoutes.DatabaseEvents.Contains(name, StringComparer.Ordinal)))
        {
            return new ConsoleInvalid("Database events only", "Database webhooks can subscribe to document, collection, backup and database.deleted events.");
        }

        var request = new CreateWebhookRequest(input.Url, input.Events, input.Description.Length > 0 ? input.Description : null, input.Enabled, input.Database);
        return await sdk.Webhooks(projectId).CreateAsync(request, cancellationToken) switch
        {
            CreatedWebhookResponse created => new ConsoleRevealed(
                new SecretReveal(
                    "Webhook created",
                    "Verify the X-TerraScale-Signature header on every delivery with this signing secret.",
                    "Signing secret",
                    created.Secret,
                    [
                        new SecretDetail("Webhook ID", created.Id),
                        new SecretDetail("Endpoint", created.Url),
                        new SecretDetail("Events", string.Join(", ", created.Events)),
                    ])
                {
                    StorageNote = SecretReveal.EncryptedNote,
                },
                WebhooksRoutes.CreateFormId,
                DashboardTones.Ok,
                created.Enabled
                    ? $"{WebhooksRoutes.HostLabel(created.Url)} is live. Send a test ping to check it."
                    : $"{WebhooksRoutes.HostLabel(created.Url)} is paused. Set up the signing secret, send a test ping, then enable it.",
                "Webhook created"),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    public static async ValueTask<ConsoleCommandOutcome> UpdateAsync(
        TerraScaleClient sdk,
        string projectId,
        UpdateWebhookInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        if (input.WebhookId.Length == 0)
        {
            return new ConsoleInvalid("Webhook required", "Choose the webhook to edit.");
        }

        if (input.Url.Length > 0 && !IsEndpointUrl(input.Url))
        {
            return new ConsoleInvalid("Check the endpoint URL", "Use a full https:// URL, without a user name, password or # part.");
        }

        if (input.Events.Count == 0)
        {
            return new ConsoleInvalid("Events required", "Subscribe to at least one event.");
        }

        var request = new UpdateWebhookRequest(Url: input.Url.Length > 0 ? input.Url : null, Events: input.Events, Description: input.Description);
        return await sdk.Webhooks(projectId).UpdateAsync(input.WebhookId, request, cancellationToken) switch
        {
            WebhookInfo updated => new ConsoleApplied(
                WebhooksRoutes.EditFormId,
                DashboardTones.Ok,
                updated.Enabled ? $"{WebhooksRoutes.HostLabel(updated.Url)} now receives {updated.Events.Count} event types." : $"{WebhooksRoutes.HostLabel(updated.Url)} remains disabled. Send a test ping before enabling it.",
                "Webhook updated"),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    public static async ValueTask<ConsoleCommandOutcome> ToggleAsync(
        TerraScaleClient sdk,
        string projectId,
        string webhookId,
        string enabledRaw,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        if (webhookId.Length == 0 || !bool.TryParse(enabledRaw, out var enabled))
        {
            return new ConsoleInvalid("Webhook required", "Choose a webhook and whether it should be enabled.");
        }

        return await sdk.Webhooks(projectId).UpdateAsync(webhookId, new UpdateWebhookRequest(Enabled: enabled), cancellationToken) switch
        {
            WebhookInfo updated => new ConsoleApplied(
                null,
                DashboardTones.Ok,
                updated.Enabled ? $"{WebhooksRoutes.HostLabel(updated.Url)} receives events again." : $"{WebhooksRoutes.HostLabel(updated.Url)} is disabled.",
                updated.Enabled ? "Webhook enabled" : "Webhook disabled"),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    public static async ValueTask<ConsoleCommandOutcome> TestAsync(
        TerraScaleClient sdk,
        string projectId,
        string webhookId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        if (webhookId.Length == 0)
        {
            return new ConsoleInvalid("Webhook required", "Choose the webhook to test.");
        }

        return await sdk.Webhooks(projectId).TestAsync(webhookId, cancellationToken) switch
        {
            WebhookDeliveryInfo delivery => new ConsoleApplied(
                null,
                WebhooksRoutes.StatusTone(delivery.Status),
                WebhooksRoutes.DescribeDelivery(delivery),
                $"Test ping: {WebhooksRoutes.StatusLabel(delivery.Status)}"),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    public static async ValueTask<ConsoleCommandOutcome> RedeliverAsync(
        TerraScaleClient sdk,
        string projectId,
        string webhookId,
        string deliveryId,
        string destination,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        if (webhookId.Length == 0 || deliveryId.Length == 0)
        {
            return new ConsoleInvalid("Webhook required", "Choose the delivery to send again.");
        }

        var client = sdk.Webhooks(projectId);
        return await client.GetAsync(webhookId, cancellationToken) switch
        {
            WebhookInfo { Enabled: false } => new ConsoleInvalid("Webhook disabled", "Enable the endpoint before redelivering events."),
            WebhookInfo endpoint when !string.Equals(endpoint.Url, destination, StringComparison.Ordinal) =>
                new ConsoleInvalid("Destination changed", "Refresh the delivery log and confirm the new URL before redelivering."),
            WebhookInfo => await QueueRedeliveryAsync(client, webhookId, deliveryId, cancellationToken),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    private static async ValueTask<ConsoleCommandOutcome> QueueRedeliveryAsync(
        WebhooksClient client,
        string webhookId,
        string deliveryId,
        CancellationToken cancellationToken) =>
        await client.RedeliverAsync(webhookId, deliveryId, cancellationToken) switch
        {
            WebhookDeliveryInfo delivery => new ConsoleApplied(
                null,
                DashboardTones.Info,
                $"Find delivery {delivery.Id} in the newest deliveries. The original entry stays unchanged.",
                "Redelivery queued"),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };

    public static async ValueTask<ConsoleCommandOutcome> RotateSecretAsync(
        TerraScaleClient sdk,
        string projectId,
        string webhookId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        if (webhookId.Length == 0)
        {
            return new ConsoleInvalid("Webhook required", "Choose the webhook whose secret should rotate.");
        }

        return await sdk.Webhooks(projectId).RotateSecretAsync(webhookId, cancellationToken) switch
        {
            RotatedWebhookSecret rotated => new ConsoleRevealed(
                new SecretReveal(
                    "Webhook secret rotated",
                    "Deliveries are now signed with this secret. The previous secret keeps verifying until it expires, so roll it out to your receiver now.",
                    "Signing secret",
                    rotated.Secret,
                    [
                        new SecretDetail("Webhook ID", rotated.Id),
                        new SecretDetail("Prefix", $"{rotated.SecretPrefix.TrimEnd('.', '…')}…"),
                        new SecretDetail("Previous secret expires", DashboardFormat.Date(rotated.PreviousSecretExpiresAt)),
                    ])
                {
                    StorageNote = SecretReveal.EncryptedNote,
                },
                null,
                DashboardTones.Ok,
                $"New deliveries for {rotated.Id} use {rotated.SecretPrefix.TrimEnd('.', '…')}….",
                "Secret rotated"),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    public static async ValueTask<ConsoleCommandOutcome> DeleteAsync(
        TerraScaleClient sdk,
        string projectId,
        string webhookId,
        string destination,
        string confirmName,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        if (webhookId.Length == 0)
        {
            return new ConsoleInvalid("Webhook required", "Choose the webhook to delete.");
        }

        var client = sdk.Webhooks(projectId);
        return await client.GetAsync(webhookId, cancellationToken) switch
        {
            WebhookInfo webhook when !string.Equals(webhook.Url, destination, StringComparison.Ordinal) =>
                new ConsoleInvalid("Destination changed", "Refresh the webhook and check its new URL. Nothing was deleted."),
            WebhookInfo webhook when !string.Equals(WebhooksRoutes.HostLabel(webhook.Url), confirmName, StringComparison.Ordinal) =>
                new ConsoleInvalid("Host name does not match", "Type the endpoint host name to confirm. Nothing was deleted."),
            WebhookInfo webhook => await DeleteConfirmedAsync(client, webhook, cancellationToken),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    private static async ValueTask<ConsoleCommandOutcome> DeleteConfirmedAsync(
        WebhooksClient client,
        WebhookInfo webhook,
        CancellationToken cancellationToken) =>
        await client.DeleteAsync(webhook.Id, cancellationToken) switch
        {
            WebhookDeletedResponse => new ConsoleApplied(
                null,
                DashboardTones.Ok,
                $"{WebhooksRoutes.EndpointLabel(webhook.Url)} was deleted. It receives no more events.",
                "Webhook deleted"),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };

    private static async ValueTask<WebhookDeliveriesModel> LoadDeliveriesAsync(
        WebhooksClient client,
        string projectId,
        WebhookInfo? webhook,
        string? before,
        CancellationToken cancellationToken)
    {
        if (webhook is null)
        {
            return new WebhookDeliveriesModel(projectId, null, [], null, null, null);
        }

        return DeliveriesOf(projectId, webhook, before, await client.ListDeliveriesPageAsync(webhook.Id, WebhooksRoutes.DeliveryLimit, before, cancellationToken));
    }

    private static WebhookDeliveriesModel DeliveriesOf(
        string projectId,
        WebhookInfo webhook,
        string? before,
        ListPageOutcome<WebhookDeliveryInfo> outcome) =>
        outcome switch
        {
            ItemPage<WebhookDeliveryInfo> page => new WebhookDeliveriesModel(projectId, webhook, page.Items, before, page.NextCursor, null),
            ApiFailure failure => new WebhookDeliveriesModel(projectId, webhook, [], before, null, DashboardErrorMapper.Map(failure)),
        };

    private static (DatabaseTarget? Target, DashboardError? Error) TargetOf(DatabaseTargetOutcome outcome) => outcome switch
    {
        DatabaseTarget target => (target, null),
        DatabaseMissing missing => (null, DatabaseTargets.MissingError(missing)),
        ApiFailure failure => (null, DashboardErrorMapper.Map(failure) with { Title = "Database unavailable" }),
    };

    private static (IReadOnlyList<WebhookInfo> Items, DashboardError? Error) UnwrapList(ListWebhooksOutcome outcome) => outcome switch
    {
        IReadOnlyList<WebhookInfo> items => ([.. items.OrderByDescending(static webhook => webhook.CreatedAt)], null),
        ApiFailure failure => ([], DashboardErrorMapper.Map(failure)),
    };

    private static bool IsEndpointUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var parsed)
        && parsed.Scheme == Uri.UriSchemeHttps
        && parsed.Host.Length > 0
        && parsed.UserInfo.Length == 0
        && parsed.Fragment.Length == 0;
}
