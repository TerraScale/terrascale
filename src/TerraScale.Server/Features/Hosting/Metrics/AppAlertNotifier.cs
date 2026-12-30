using System.Globalization;
using System.Net;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Webhooks;
using TerraScale.Server.Infrastructure;
using TerraScale.Server.Infrastructure.Mail;

namespace TerraScale.Server.Features.Hosting.Metrics;

internal sealed partial class AppAlertNotifier(
    SystemStore systemStore,
    AuthStore authStore,
    MailOutbox mailOutbox,
    WebhookStore webhookStore,
    WebhookDispatcher webhookDispatcher,
    WebhookConfig webhookConfig,
    ILogger<AppAlertNotifier> logger) : IAppAlertSink
{
    public const string WebhookEventType = "app.alert";

    public async ValueTask NotifyAsync(AppAlertEvent alert, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(alert);
        if (alert.EmailEnabled)
        {
            await SendEmailAsync(alert, cancellationToken).ConfigureAwait(false);
        }

        if (alert.WebhookEnabled)
        {
            await SendWebhooksAsync(alert, cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask SendEmailAsync(AppAlertEvent alert, CancellationToken cancellationToken)
    {
        if (!mailOutbox.IsConfigured)
        {
            return;
        }

        var project = await systemStore.GetProjectAsync(alert.ProjectId, cancellationToken).ConfigureAwait(false) switch
        {
            ProjectInfo info => info,
            SystemNotFound or SystemStorageError => null,
        };
        if (project is null)
        {
            return;
        }

        var owner = await authStore.GetUserByIdAsync(project.OwnerId, cancellationToken).ConfigureAwait(false) switch
        {
            UserInfo { EmailVerified: true } user => user,
            UserInfo or UserNotFound or SystemStorageError => null,
        };
        if (owner is null)
        {
            return;
        }

        var stateLabel = alert.Transition == AppAlertTransition.Started ? "started" : "recovered";
        var subject = alert.Transition == AppAlertTransition.Started
            ? $"[Alert] {alert.App}: {alert.Kind} firing"
            : $"[Resolved] {alert.App}: {alert.Kind} recovered";
        var text = alert.Summary;
        var html = $"<p>{WebUtility.HtmlEncode(alert.Summary)}</p>";
        var idempotencyKey = string.Create(
            CultureInfo.InvariantCulture,
            $"app_alert_{alert.ProjectId}_{alert.App}_{alert.Kind}_{alert.Episode}_{stateLabel}");
        var mail = new OutgoingMail(owner.Email, subject, text, html, MailPriority.High, idempotencyKey);
        switch (await mailOutbox.EnqueueAsync(mail, cancellationToken).ConfigureAwait(false))
        {
            case MailEnqueued:
                break;
            case MailQueueUnavailable unavailable:
                LogEmailSkipped(logger, alert.App, alert.Kind, unavailable.Reason);
                break;
        }
    }

    private async ValueTask SendWebhooksAsync(AppAlertEvent alert, CancellationToken cancellationToken)
    {
        var hooks = await webhookStore.GetProjectWebhooksAsync(alert.ProjectId, cancellationToken).ConfigureAwait(false) switch
        {
            IReadOnlyList<WebhookRecord> records => records,
            WebhookStorageFailure failure => LogHookReadFailure(failure),
        };
        var matching = new List<WebhookRecord>();
        for (var i = 0; i < hooks.Count; i++)
        {
            var hook = hooks[i];
            if (hook.Enabled && hook.Events.Contains(WebhookEventType, StringComparer.Ordinal))
            {
                matching.Add(hook);
            }
        }

        if (matching.Count == 0)
        {
            return;
        }

        var stateLabel = alert.Transition == AppAlertTransition.Started ? AppAlertStatuses.Firing : "recovered";
        var eventId = string.Create(
            CultureInfo.InvariantCulture,
            $"evt_app_alert_{alert.ProjectId}_{alert.App}_{alert.Kind}_{alert.Episode}_{stateLabel}");
        var data = new AppAlertEventData(
            alert.App,
            alert.Kind,
            stateLabel,
            alert.Episode,
            alert.Value,
            alert.Limit,
            alert.WindowMinutes,
            alert.Summary);
        var payload = WebhookPayloads.Serialize(eventId, WebhookEventType, alert.ProjectId, alert.OccurredAt, data);
        var deliveries = new List<NewWebhookDelivery>(matching.Count);
        for (var i = 0; i < matching.Count; i++)
        {
            var hook = matching[i];
            deliveries.Add(new NewWebhookDelivery(
                WebhookPayloads.DeliveryIdFor(hook.Id, eventId, alert.OccurredAt),
                hook.Id,
                alert.ProjectId,
                string.Empty,
                eventId,
                WebhookEventType,
                payload,
                Math.Max(1, webhookConfig.MaxAttempts),
                alert.OccurredAt));
        }

        switch (await webhookStore.InsertDeliveriesAsync(deliveries, cancellationToken).ConfigureAwait(false))
        {
            case WebhookDeliveriesInserted inserted:
                if (inserted.Records is { Count: > 0 } records && inserted.Inserted == deliveries.Count)
                {
                    webhookDispatcher.ScheduleSavedDeliveries(records);
                }
                else
                {
                    webhookDispatcher.ScheduleHookScans(deliveries);
                }

                break;
            case WebhookStorageFailure failure:
                LogWebhookFailure(logger, alert.App, alert.Kind, failure.Message);
                break;
        }
    }

    private IReadOnlyList<WebhookRecord> LogHookReadFailure(WebhookStorageFailure failure)
    {
        LogWebhookFailure(logger, string.Empty, WebhookEventType, failure.Message);
        return [];
    }

    [LoggerMessage(EventId = 7470, Level = LogLevel.Warning, Message = "App alert email for {App}/{Kind} was skipped: {Reason}")]
    private static partial void LogEmailSkipped(ILogger logger, string app, string kind, string reason);

    [LoggerMessage(EventId = 7471, Level = LogLevel.Warning, Message = "App alert webhook for {App}/{Kind} failed: {Reason}")]
    private static partial void LogWebhookFailure(ILogger logger, string app, string kind, string reason);
}
