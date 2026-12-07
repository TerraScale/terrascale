using TerraScale.Dashboard.Pages.Webhooks.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Webhooks.ViewModels;

public sealed class WebhooksViewModel(TimeProvider timeProvider)
{
    public async ValueTask<WebhooksTabModel> LoadAsync(
        TerraScaleClient sdk,
        string projectId,
        string? selectedId,
        DashboardLiveEvent? trigger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        var client = sdk.Webhooks(projectId);
        var (webhooks, error) = UnwrapList(await client.ListAsync(cancellationToken));
        var selected = webhooks.FirstOrDefault(webhook => string.Equals(webhook.Id, selectedId, StringComparison.Ordinal))
            ?? (webhooks.Count > 0 ? webhooks[0] : null);
        var deliveries = await LoadDeliveriesAsync(client, projectId, selected, cancellationToken);
        return new WebhooksTabModel(projectId, webhooks, error, deliveries, ConsoleActions.LiveLabel(trigger, timeProvider.GetUtcNow()));
    }

    public static async ValueTask<WebhookCommandOutcome> CreateAsync(
        TerraScaleClient sdk,
        string projectId,
        CreateWebhookInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        if (!IsEndpointUrl(input.Url))
        {
            return new WebhookValidationFailed("Endpoint URL required", "Enter an absolute http or https endpoint URL.");
        }

        if (input.Events.Count == 0)
        {
            return new WebhookValidationFailed("Events required", "Subscribe to at least one event.");
        }

        var request = new CreateWebhookRequest(input.Url, input.Events, input.Description.Length > 0 ? input.Description : null, true);
        return await sdk.Webhooks(projectId).CreateAsync(request, cancellationToken) switch
        {
            CreatedWebhookResponse created => new WebhookRevealed(
                created.Id,
                new SecretReveal(
                    "Webhook created",
                    "Verify the X-TerraScale-Signature header on every delivery with this signing secret.",
                    "Signing secret",
                    created.Secret,
                    [
                        new SecretDetail("Webhook ID", created.Id),
                        new SecretDetail("Endpoint", created.Url),
                        new SecretDetail("Events", string.Join(", ", created.Events)),
                    ]),
                WebhooksRoutes.CreateFormId,
                DashboardTones.Ok,
                $"Webhook {created.Id} is live. Send a test ping to check it.",
                "Webhook created"),
            ApiFailure failure => new WebhookApiFailed(failure),
        };
    }

    public static async ValueTask<WebhookCommandOutcome> UpdateAsync(
        TerraScaleClient sdk,
        string projectId,
        UpdateWebhookInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        if (input.WebhookId.Length == 0)
        {
            return new WebhookValidationFailed("Webhook required", "Choose the webhook to edit.");
        }

        if (!IsEndpointUrl(input.Url))
        {
            return new WebhookValidationFailed("Endpoint URL required", "Enter an absolute http or https endpoint URL.");
        }

        if (input.Events.Count == 0)
        {
            return new WebhookValidationFailed("Events required", "Subscribe to at least one event.");
        }

        var request = new UpdateWebhookRequest(Url: input.Url, Events: input.Events, Description: input.Description);
        return await sdk.Webhooks(projectId).UpdateAsync(input.WebhookId, request, cancellationToken) switch
        {
            WebhookInfo updated => new WebhookMutated(updated.Id, DashboardTones.Ok, $"{updated.Url} now receives {updated.Events.Count} event types.", "Webhook updated"),
            ApiFailure failure => new WebhookApiFailed(failure),
        };
    }

    public static async ValueTask<WebhookCommandOutcome> ToggleAsync(
        TerraScaleClient sdk,
        string projectId,
        string webhookId,
        string enabledRaw,
        string? selectedId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        if (webhookId.Length == 0 || !bool.TryParse(enabledRaw, out var enabled))
        {
            return new WebhookValidationFailed("Webhook required", "Choose a webhook and whether it should be enabled.");
        }

        return await sdk.Webhooks(projectId).UpdateAsync(webhookId, new UpdateWebhookRequest(Enabled: enabled), cancellationToken) switch
        {
            WebhookInfo updated => new WebhookMutated(
                selectedId,
                DashboardTones.Ok,
                updated.Enabled ? $"{updated.Url} receives events again." : $"{updated.Url} is paused.",
                updated.Enabled ? "Webhook enabled" : "Webhook disabled"),
            ApiFailure failure => new WebhookApiFailed(failure),
        };
    }

    public static async ValueTask<WebhookCommandOutcome> TestAsync(
        TerraScaleClient sdk,
        string projectId,
        string webhookId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        if (webhookId.Length == 0)
        {
            return new WebhookValidationFailed("Webhook required", "Choose the webhook to test.");
        }

        return await sdk.Webhooks(projectId).TestAsync(webhookId, cancellationToken) switch
        {
            WebhookDeliveryInfo delivery => new WebhookMutated(
                webhookId,
                WebhooksRoutes.StatusTone(delivery.Status),
                WebhooksRoutes.DescribeDelivery(delivery),
                $"Test ping {delivery.Status}"),
            ApiFailure failure => new WebhookApiFailed(failure),
        };
    }

    public static async ValueTask<WebhookCommandOutcome> RedeliverAsync(
        TerraScaleClient sdk,
        string projectId,
        string webhookId,
        string deliveryId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        if (webhookId.Length == 0 || deliveryId.Length == 0)
        {
            return new WebhookValidationFailed("Webhook required", "Choose the delivery to send again.");
        }

        return await sdk.Webhooks(projectId).RedeliverAsync(webhookId, deliveryId, cancellationToken) switch
        {
            WebhookDeliveryInfo delivery => new WebhookMutated(
                webhookId,
                WebhooksRoutes.StatusTone(delivery.Status),
                WebhooksRoutes.DescribeDelivery(delivery),
                $"Redelivery {delivery.Status}"),
            ApiFailure failure => new WebhookApiFailed(failure),
        };
    }

    public static async ValueTask<WebhookCommandOutcome> RotateSecretAsync(
        TerraScaleClient sdk,
        string projectId,
        string webhookId,
        string? selectedId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        if (webhookId.Length == 0)
        {
            return new WebhookValidationFailed("Webhook required", "Choose the webhook whose secret should rotate.");
        }

        return await sdk.Webhooks(projectId).RotateSecretAsync(webhookId, cancellationToken) switch
        {
            RotatedWebhookSecret rotated => new WebhookRevealed(
                selectedId,
                new SecretReveal(
                    "Webhook secret rotated",
                    "Deliveries are now signed with this secret. The previous secret keeps verifying until it expires, so roll it out to your receiver now.",
                    "Signing secret",
                    rotated.Secret,
                    [
                        new SecretDetail("Webhook ID", rotated.Id),
                        new SecretDetail("Prefix", rotated.SecretPrefix),
                        new SecretDetail("Previous secret expires", DashboardFormat.Date(rotated.PreviousSecretExpiresAt)),
                    ]),
                null,
                DashboardTones.Ok,
                $"New deliveries for {rotated.Id} use {rotated.SecretPrefix}….",
                "Secret rotated"),
            ApiFailure failure => new WebhookApiFailed(failure),
        };
    }

    public static async ValueTask<WebhookCommandOutcome> DeleteAsync(
        TerraScaleClient sdk,
        string projectId,
        string webhookId,
        string? selectedId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        if (webhookId.Length == 0)
        {
            return new WebhookValidationFailed("Webhook required", "Choose the webhook to delete.");
        }

        return await sdk.Webhooks(projectId).DeleteAsync(webhookId, cancellationToken) switch
        {
            WebhookDeletedResponse => new WebhookMutated(
                string.Equals(selectedId, webhookId, StringComparison.Ordinal) ? null : selectedId,
                DashboardTones.Ok,
                "The webhook was deleted.",
                "Webhook deleted"),
            ApiFailure failure => new WebhookApiFailed(failure),
        };
    }

    private static async ValueTask<WebhookDeliveriesModel> LoadDeliveriesAsync(
        WebhooksClient client,
        string projectId,
        WebhookInfo? webhook,
        CancellationToken cancellationToken)
    {
        if (webhook is null)
        {
            return new WebhookDeliveriesModel(projectId, null, [], null);
        }

        return await client.ListDeliveriesAsync(webhook.Id, WebhooksRoutes.DeliveryLimit, cancellationToken) switch
        {
            IReadOnlyList<WebhookDeliveryInfo> items => new WebhookDeliveriesModel(projectId, webhook, [.. items.OrderByDescending(static delivery => delivery.CreatedAt)], null),
            ApiFailure failure => new WebhookDeliveriesModel(projectId, webhook, [], DashboardErrorMapper.Map(failure)),
        };
    }

    private static (IReadOnlyList<WebhookInfo> Items, DashboardError? Error) UnwrapList(ListWebhooksOutcome outcome) => outcome switch
    {
        IReadOnlyList<WebhookInfo> items => ([.. items.OrderByDescending(static webhook => webhook.CreatedAt)], null),
        ApiFailure failure => ([], DashboardErrorMapper.Map(failure)),
    };

    private static bool IsEndpointUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var parsed) && parsed.Scheme is "http" or "https";
}
