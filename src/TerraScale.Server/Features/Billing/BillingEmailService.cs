using System.Security.Cryptography;
using System.Text;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Infrastructure;
using TerraScale.Server.Infrastructure.Mail;

namespace TerraScale.Server.Features.Billing;

public readonly record struct PlanActivatedNotice;

public readonly record struct PaymentFailedNotice;

public readonly record struct SubscriptionSuspendedNotice;

public readonly record struct CancellationScheduledNotice;

public readonly record struct SubscriptionEndedNotice;

public readonly union BillingEmailKind(PlanActivatedNotice, PaymentFailedNotice, SubscriptionSuspendedNotice, CancellationScheduledNotice, SubscriptionEndedNotice);

public readonly record struct UsageNotice(string? ProjectId, string? ProjectName, bool PlatformOwned, bool Storage, string Period, PlanInfo Plan, int Percent, long Used, long Limit);

public readonly record struct BillingEmailsQueued(int Count);

public readonly record struct BillingEmailsSkipped(string Reason);

public readonly union BillingEmailOutcome(BillingEmailsQueued, BillingEmailsSkipped, SystemStorageError);

public sealed class BillingEmailService(AuthStore authStore, AuthMailContent content, MailOutbox outbox, ServerConfig config)
{
    private const string FreePlanSlug = "free";

    public bool IsConfigured => outbox.IsConfigured;

    internal async ValueTask<BillingEmailOutcome> NotifyUsageAsync(
        string userId, string key, UsageNotice notice, CancellationToken cancellationToken) =>
        await authStore.GetUserByIdAsync(userId, cancellationToken) switch
        {
            UserInfo { EmailVerified: true } user => await QueueUsageAsync(user, key, notice, cancellationToken),
            UserInfo or UserNotFound => new BillingEmailsSkipped("No verified billing address."),
            SystemStorageError failure => failure,
        };

    private async ValueTask<BillingEmailOutcome> QueueUsageAsync(
        UserInfo user, string key, UsageNotice notice, CancellationToken cancellationToken)
    {
        var mail = await content.RequestThresholdAsync(user, notice, cancellationToken);
        return await outbox.EnqueueAsync(mail with { IdempotencyKey = key }, cancellationToken) switch
        {
            MailEnqueued => new BillingEmailsQueued(1),
            MailQueueUnavailable unavailable => outbox.IsConfigured
                ? new SystemStorageError(unavailable.Reason)
                : new BillingEmailsSkipped(unavailable.Reason),
        };
    }

    public static IReadOnlyList<BillingEmailKind> Classify(BillingTransition transition)
    {
        ArgumentNullException.ThrowIfNull(transition);
        var kinds = new List<BillingEmailKind>(2);
        var planChanged = !string.Equals(transition.NewPlanSlug, transition.PreviousPlanSlug, StringComparison.Ordinal);
        if (planChanged
            && transition.NewPlanSlug != FreePlanSlug
            && transition.NewStatus is "active" or "trialing")
        {
            kinds.Add(new PlanActivatedNotice());
        }

        if (transition.NewStatus == "past_due"
            && transition.PreviousStatus != "past_due")
        {
            kinds.Add(new PaymentFailedNotice());
        }

        if (transition.NewStatus == "unpaid"
            && transition.PreviousStatus != "unpaid")
        {
            kinds.Add(new SubscriptionSuspendedNotice());
        }

        if (!transition.PreviousCancelAtPeriodEnd && transition.CancelAtPeriodEnd)
        {
            kinds.Add(new CancellationScheduledNotice());
        }

        var canceled = transition.NewStatus == "canceled" && transition.PreviousStatus != "canceled";
        var downgraded = planChanged && transition.NewPlanSlug == FreePlanSlug;
        if (canceled || downgraded)
        {
            kinds.Add(new SubscriptionEndedNotice());
        }

        return kinds;
    }

    public async ValueTask<BillingEmailOutcome> NotifyTransitionAsync(BillingTransition transition, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transition);
        if (!outbox.IsConfigured)
        {
            return new BillingEmailsSkipped("Email delivery is not configured on this node.");
        }

        var kinds = Classify(transition);
        if (kinds.Count == 0)
        {
            return new BillingEmailsQueued(0);
        }

        var user = await authStore.GetUserByIdAsync(transition.UserId, cancellationToken);
        return user switch
        {
            UserInfo info => await QueueAsync(info, transition, kinds, cancellationToken),
            UserNotFound missing => new BillingEmailsSkipped($"User '{missing.UserId}' no longer exists."),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<BillingEmailOutcome> QueueAsync(
        UserInfo user,
        BillingTransition transition,
        IReadOnlyList<BillingEmailKind> kinds,
        CancellationToken cancellationToken)
    {
        var account = $"{transition.UserId}:{transition.SubscriptionId}";
        var plans = $"{transition.PreviousPlanSlug}:{transition.NewPlanSlug}";
        var statuses = $"{transition.PreviousStatus}:{transition.NewStatus}";
        var cancellation = $"{transition.PreviousCancelAtPeriodEnd}:{transition.CancelAtPeriodEnd}";
        var period = transition.CurrentPeriodEnd?.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        var material = Encoding.UTF8.GetBytes($"{account}:{plans}:{statuses}:{cancellation}:{period}");
        var identity = Convert.ToHexStringLower(SHA256.HashData(material));
        var queued = 0;
        string? unavailableReason = null;
        foreach (var kind in kinds)
        {
            var mail = await ComposeAsync(kind, user, transition, cancellationToken);
            var notice = kind switch
            {
                PlanActivatedNotice => "activated",
                PaymentFailedNotice => "failed",
                SubscriptionSuspendedNotice => "suspended",
                CancellationScheduledNotice => "scheduled",
                SubscriptionEndedNotice => "ended",
            };
            var key = $"billing_{notice}_{identity}";
            switch (await outbox.EnqueueAsync(mail with { IdempotencyKey = key }, cancellationToken))
            {
                case MailEnqueued:
                    queued++;
                    break;
                case MailQueueUnavailable unavailable:
                    unavailableReason ??= unavailable.Reason;
                    break;
            }
        }

        return queued == kinds.Count
            ? new BillingEmailsQueued(queued)
            : new BillingEmailsSkipped(unavailableReason ?? "The email queue is unavailable.");
    }

    private ValueTask<OutgoingMail> ComposeAsync(
        BillingEmailKind kind,
        UserInfo user,
        BillingTransition transition,
        CancellationToken cancellationToken) =>
        kind switch
        {
            PlanActivatedNotice => content.PlanActivatedAsync(user.Email, user.Name, transition.NewPlanName, cancellationToken),
            PaymentFailedNotice => content.PaymentFailedAsync(user.Email, user.Name, transition.NewPlanName, cancellationToken),
            SubscriptionSuspendedNotice => RazorSliceMailRenderer.RenderSubscriptionSuspendedAsync(
                user.Email,
                user.Name,
                transition.NewPlanName,
                $"{config.PublicUrl.TrimEnd('/')}{AuthMailContent.BillingPath}",
                cancellationToken),
            CancellationScheduledNotice => content.CancellationScheduledAsync(
                user.Email,
                user.Name,
                transition.NewPlanName,
                transition.CurrentPeriodEnd,
                cancellationToken),
            SubscriptionEndedNotice => content.SubscriptionEndedAsync(user.Email, user.Name, transition.PreviousPlanName, cancellationToken),
        };
}
