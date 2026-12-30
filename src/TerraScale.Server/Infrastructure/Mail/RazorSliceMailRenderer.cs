using System.Globalization;
using RazorSlices;
using TerraScale.Server.Infrastructure.Mail.Slices;

namespace TerraScale.Server.Infrastructure.Mail;

public sealed class RazorSliceMailRenderer : IMailRenderer
{
    public ValueTask<OutgoingMail> RenderAsync(TransactionalMail mail, CancellationToken cancellationToken) => mail switch
    {
        VerifyEmailMail verify => RenderVerifyEmailAsync(verify, cancellationToken),
        PasswordResetMail reset => RenderPasswordResetAsync(reset, cancellationToken),
        SignInCodeMail code => RenderSignInCodeAsync(code, cancellationToken),
        MagicLinkMail magic => RenderMagicLinkAsync(magic, cancellationToken),
        EmailChangeCodeMail changeCode => RenderEmailChangeCodeAsync(changeCode, cancellationToken),
        EmailChangeNoticeMail changeNotice => RenderEmailChangeNoticeAsync(changeNotice, cancellationToken),
        ProjectInviteMail invite => RenderProjectInviteAsync(invite, cancellationToken),
        PlanActivatedMail activated => RenderPlanActivatedAsync(activated, cancellationToken),
        RequestThresholdMail usage => RenderBillingNoticeAsync(usage.To, UsageNotice(usage), cancellationToken),
        PaymentFailedMail failed => RenderPaymentFailedAsync(failed, cancellationToken),
        CancellationScheduledMail scheduled => RenderCancellationScheduledAsync(scheduled, cancellationToken),
        SubscriptionEndedMail ended => RenderSubscriptionEndedAsync(ended, cancellationToken),
        TransferNoticeMail transfer => RenderTransferNoticeAsync(transfer, cancellationToken),
    };

    private static BillingNoticeSliceModel UsageNotice(RequestThresholdMail usage) => new(
        usage.Storage
            ? $"You've reached {usage.Percent}% of your TerraScale storage allowance"
            : $"You've reached {usage.Percent}% of your TerraScale database operation allowance",
        usage.Storage ? $"Review your {usage.PlanName} storage." : $"Review your {usage.PlanName} usage for {usage.Period} UTC.",
        $"{usage.Percent}% reached",
        MailBannerTone.Warning,
        ResolveRecipientName(usage.RecipientName, usage.To),
        usage.Storage ? StorageUsageText(usage) : OperationUsageText(usage),
        usage.PlanName,
        null,
        "Review usage",
        usage.BillingUrl,
        usage.Storage
            ? "Storage counts database files, files and backups."
            : "The allowance resets on the first day of each month at midnight UTC. Reads served from the CDN cache are free.");

    private static string OperationUsageText(RequestThresholdMail usage) =>
        usage.ProjectId is not null
            ? $"Project {ProjectLabel(usage)} has used {usage.Used:N0} of the {usage.Limit:N0} database operations its assigned {usage.PlanName} plan includes this month. " +
                "The plan is assigned without billing, so nothing extra is charged and no extra operations can be bought: operations in this project stop at the limit until the next UTC month. " +
                AssignedPlanChange(usage)
            : $"Your projects have used {usage.Used:N0} of {usage.Limit:N0} included database operations this month. " +
                (usage.PlanName switch
                {
                    "Hobby" => "Upgrade to Pro for more operations or wait for the next UTC month.",
                    "Pro" => "Database operations stop at the limit unless you set a cap for this UTC month. Stripe automatically bills extra operations at $0.75 per million up to that cap.",
                    _ => "Upgrade for more operations or wait for the next UTC month.",
                });

    private static string StorageUsageText(RequestThresholdMail usage) =>
        (usage.ProjectId is not null
            ? $"Project {ProjectLabel(usage)} stores {Gib(usage.Used)} of the {Gib(usage.Limit)} its assigned {usage.PlanName} plan allows. "
            : $"Your projects together store {Gib(usage.Used)} of the {Gib(usage.Limit)} your {usage.PlanName} plan allows. ")
        + "At the limit, writes that add data are refused; reads and deletes keep working. "
        + (usage switch
            {
                { ProjectId: not null } => "Delete files, documents or backups to free space. The plan is assigned without billing, so more storage cannot be bought. " + AssignedPlanChange(usage),
                { Limit: >= Features.Billing.PlanInfo.ProMaxAuthorizedStorageBytes } => "Delete files, documents or backups to free space. This is the most storage the plan can hold, so no more can be added. To talk about your needs, write to support@terrascale.tech.",
                { PlanSlug: "free" or "hobby" } => "Delete files, documents or backups, or upgrade the plan for more storage.",
                { PlanSlug: "pro" } => "Delete files, documents or backups, or, with a Stripe Pro subscription, authorize extra storage in Billing up to 500 GiB in total.",
                _ => "Delete files, documents or backups to free space.",
            });

    private static string ProjectLabel(RequestThresholdMail usage) =>
        usage.ProjectName is { Length: > 0 } name ? name : usage.ProjectId ?? string.Empty;

    private static string AssignedPlanChange(RequestThresholdMail usage) =>
        usage.PlatformOwned
            ? "You can change the assigned plan in Admin."
            : "To change the assigned plan, contact TerraScale support at support@terrascale.tech.";

    private static string Gib(long bytes) =>
        bytes >= 1_073_741_824L
            ? (bytes / 1_073_741_824d).ToString("0.##", CultureInfo.InvariantCulture) + " GiB"
            : (bytes / 1_048_576d).ToString("0.##", CultureInfo.InvariantCulture) + " MiB";

    private static async ValueTask<OutgoingMail> RenderVerifyEmailAsync(
        VerifyEmailMail mail,
        CancellationToken cancellationToken)
    {
        var greeting = ResolveRecipientName(mail.RecipientName, mail.To);
        var model = mail with { RecipientName = greeting };
        var html = await VerifyEmail.Create(model).RenderAsync(cancellationToken: cancellationToken);
        var text = BuildPlainText(
            greeting,
            "Confirm this email address to finish setting up your TerraScale account and to link Google or GitHub sign-in.",
            [],
            "Verify email address",
            mail.VerifyUrl,
            "This link expires in 24 hours. If you did not create a TerraScale account, you can ignore this email.");
        return new OutgoingMail(mail.To, "Verify your TerraScale email address", text, html, MailPriority.High);
    }

    private static async ValueTask<OutgoingMail> RenderPasswordResetAsync(
        PasswordResetMail mail,
        CancellationToken cancellationToken)
    {
        var greeting = ResolveRecipientName(mail.RecipientName, mail.To);
        var model = mail with { RecipientName = greeting };
        var html = await PasswordReset.Create(model).RenderAsync(cancellationToken: cancellationToken);
        var text = BuildPlainText(
            greeting,
            "We received a request to reset the password for your TerraScale account. Choose a new password with the button below.",
            [],
            "Reset password",
            mail.ResetUrl,
            "This link expires in 1 hour and can be used once. Resetting your password signs out every session. " +
            "If you did not ask for a reset, you can ignore this email.");
        return new OutgoingMail(mail.To, "Reset your TerraScale password", text, html, MailPriority.High);
    }

    private static async ValueTask<OutgoingMail> RenderSignInCodeAsync(
        SignInCodeMail mail,
        CancellationToken cancellationToken)
    {
        var greeting = ResolveRecipientName(mail.RecipientName, mail.To);
        var model = mail with { RecipientName = greeting };
        var html = await SignInCode.Create(model).RenderAsync(cancellationToken: cancellationToken);
        var text = BuildPlainTextWithoutAction(
            greeting,
            "Enter this 6-digit code on TerraScale to finish signing in.",
            mail.EndsKeys ? [SignInCodeMail.EndsKeysNote, string.Empty, $"Sign-in code: {mail.Code}"] : [$"Sign-in code: {mail.Code}"],
            "This code expires in 30 minutes and can only be used once. If you did not request a sign-in code, you can ignore this email.");
        return new OutgoingMail(mail.To, "Your TerraScale sign-in code", text, html, MailPriority.High);
    }

    private static async ValueTask<OutgoingMail> RenderMagicLinkAsync(
        MagicLinkMail mail,
        CancellationToken cancellationToken)
    {
        var greeting = ResolveRecipientName(mail.RecipientName, mail.To);
        var model = mail with { RecipientName = greeting };
        var html = await MagicLink.Create(model).RenderAsync(cancellationToken: cancellationToken);
        var text = BuildPlainText(
            greeting,
            "Use the single-use link below to sign in to your TerraScale account without a password.",
            [],
            "Sign in to TerraScale",
            mail.SignInUrl,
            "This link expires in 10 minutes and can only be used once. If you did not request it, you can ignore this email.");
        return new OutgoingMail(mail.To, "Sign in to TerraScale", text, html, MailPriority.High);
    }

    private static async ValueTask<OutgoingMail> RenderEmailChangeCodeAsync(
        EmailChangeCodeMail mail,
        CancellationToken cancellationToken)
    {
        var greeting = ResolveRecipientName(mail.RecipientName, mail.To);
        var model = mail with { RecipientName = greeting };
        var html = await EmailChangeCode.Create(model).RenderAsync(cancellationToken: cancellationToken);
        var text = BuildPlainTextWithoutAction(
            greeting,
            $"Enter this 6-digit code in your TerraScale account settings to change your sign-in email to {mail.NewEmail}.",
            [$"Confirmation code: {mail.Code}"],
            "This code expires in 10 minutes and can only be used once. Completing the change signs out all other sessions.");
        return new OutgoingMail(mail.To, "Confirm your new TerraScale email", text, html, MailPriority.High);
    }

    private static async ValueTask<OutgoingMail> RenderEmailChangeNoticeAsync(
        EmailChangeNoticeMail mail,
        CancellationToken cancellationToken)
    {
        var greeting = ResolveRecipientName(mail.RecipientName, mail.To);
        var model = mail with { RecipientName = greeting };
        var html = await EmailChangeNotice.Create(model).RenderAsync(cancellationToken: cancellationToken);
        var text = BuildPlainTextWithoutAction(
            greeting,
            $"Someone requested to change the sign-in email for your TerraScale account to {mail.NewEmail}.",
            [],
            "No change is applied until the 6-digit code sent to the new address is verified. If you did not request this change, change your password and revoke active sessions.");
        return new OutgoingMail(mail.To, "Email change requested on your TerraScale account", text, html, MailPriority.High);
    }

    private static async ValueTask<OutgoingMail> RenderProjectInviteAsync(
        ProjectInviteMail mail,
        CancellationToken cancellationToken)
    {
        var html = await ProjectInvite.Create(mail).RenderAsync(cancellationToken: cancellationToken);
        var subject = $"You were invited to {mail.ProjectName} on TerraScale";
        var intro = $"{mail.InviterEmail} invited you to join project '{mail.ProjectName}' as {mail.Role}. " +
            "Sign in with this email address and accept the invitation below.";
        string[] details =
        [
            $"Project: {mail.ProjectName}",
            $"Role: {mail.Role}",
            $"Invited by: {mail.InviterEmail}",
        ];
        var text = BuildPlainText(
            mail.To,
            intro,
            details,
            "Accept project invitation",
            mail.AcceptUrl,
            "This invitation expires in 7 days and can only be accepted by the invited email address. " +
            "If you were not expecting this invitation, you can ignore this email.");
        return new OutgoingMail(mail.To, subject, text, html, MailPriority.Bulk);
    }

    private static ValueTask<OutgoingMail> RenderPlanActivatedAsync(
        PlanActivatedMail mail,
        CancellationToken cancellationToken)
    {
        var greeting = ResolveRecipientName(mail.RecipientName, mail.To);
        var model = new BillingNoticeSliceModel(
            $"Your TerraScale {mail.PlanName} plan is active",
            $"Your {mail.PlanName} plan limits are active across your projects.",
            "Plan active",
            MailBannerTone.Success,
            greeting,
            $"Your account is now on the {mail.PlanName} plan and its limits apply " +
            "to every project you own right away.",
            mail.PlanName,
            null,
            "View billing",
            mail.BillingUrl,
            "Receipts and invoices are emailed by Stripe. You can change or cancel your plan at any time from the billing page.");
        return RenderBillingNoticeAsync(mail.To, model, cancellationToken);
    }

    private static ValueTask<OutgoingMail> RenderPaymentFailedAsync(
        PaymentFailedMail mail,
        CancellationToken cancellationToken)
    {
        var greeting = ResolveRecipientName(mail.RecipientName, mail.To);
        var model = new BillingNoticeSliceModel(
            "Action required: your TerraScale payment failed",
            $"Update your payment method to keep your {mail.PlanName} plan active.",
            "Payment failed",
            MailBannerTone.Warning,
            greeting,
            $"We could not collect the latest payment for your {mail.PlanName} plan. Update your payment method " +
            "to keep your projects running without interruption.",
            mail.PlanName,
            null,
            "Update payment method",
            mail.BillingUrl,
            "Stripe retries the charge automatically. If payment keeps failing, the subscription is canceled " +
            "and your account returns to the Free plan limits.");
        return RenderBillingNoticeAsync(mail.To, model, cancellationToken);
    }

    internal static ValueTask<OutgoingMail> RenderSubscriptionSuspendedAsync(
        string to,
        string recipientName,
        string planName,
        string billingUrl,
        CancellationToken cancellationToken)
    {
        var greeting = ResolveRecipientName(recipientName, to);
        var model = new BillingNoticeSliceModel(
            $"Action required: your TerraScale {planName} plan is paused",
            $"Free plan limits now apply. Pay your overdue invoice in Billing to restore your {planName} plan.",
            "Subscription unpaid",
            MailBannerTone.Warning,
            greeting,
            $"Your {planName} subscription is unpaid and Free plan limits now apply to your account. " +
            "Your existing data stays intact, and paying the overdue invoice in Billing restores your plan limits right away.",
            planName,
            null,
            "Pay overdue invoice",
            billingUrl,
            $"Open Billing to pay the overdue invoice and restore your {planName} plan.");
        return RenderBillingNoticeAsync(to, model, cancellationToken);
    }

    private static ValueTask<OutgoingMail> RenderCancellationScheduledAsync(
        CancellationScheduledMail mail,
        CancellationToken cancellationToken)
    {
        var greeting = ResolveRecipientName(mail.RecipientName, mail.To);
        var periodEndLabel = mail.PeriodEnd is { } end
            ? end.UtcDateTime.ToString("MMMM d, yyyy", CultureInfo.InvariantCulture)
            : null;
        var intro = periodEndLabel is not null
            ? $"Your {mail.PlanName} plan will stay active until {periodEndLabel} and then return to the Free plan."
            : $"Your {mail.PlanName} plan will stay active until the end of the current billing period and then return to the Free plan.";
        var preheader = periodEndLabel is not null
            ? $"Your {mail.PlanName} plan stays active until {periodEndLabel}."
            : $"Your {mail.PlanName} plan stays active until the end of the billing period.";
        var model = new BillingNoticeSliceModel(
            $"Your TerraScale {mail.PlanName} plan is set to cancel",
            preheader,
            "Cancellation scheduled",
            MailBannerTone.Neutral,
            greeting,
            intro,
            mail.PlanName,
            periodEndLabel,
            "Keep my plan",
            mail.BillingUrl,
            "Changed your mind? Resume the subscription from the billing page before the period ends.");
        return RenderBillingNoticeAsync(mail.To, model, cancellationToken);
    }

    private static ValueTask<OutgoingMail> RenderSubscriptionEndedAsync(
        SubscriptionEndedMail mail,
        CancellationToken cancellationToken)
    {
        var greeting = ResolveRecipientName(mail.RecipientName, mail.To);
        var model = new BillingNoticeSliceModel(
            "Your TerraScale subscription has ended",
            $"Your {mail.PlanName} subscription has ended and your account returned to Free.",
            "Subscription ended",
            MailBannerTone.Neutral,
            greeting,
            $"Your {mail.PlanName} subscription has ended and your account is back on the Free plan. " +
            "Projects above the Free plan limits keep their data but cannot grow until you upgrade again.",
            mail.PlanName,
            null,
            "Choose a plan",
            mail.BillingUrl,
            "If this was unexpected, check your payment method at https://terrascale.tech/app/billing or contact support@terrascale.tech.");
        return RenderBillingNoticeAsync(mail.To, model, cancellationToken);
    }

    private static async ValueTask<OutgoingMail> RenderBillingNoticeAsync(
        string to,
        BillingNoticeSliceModel model,
        CancellationToken cancellationToken)
    {
        var html = await BillingNotice.Create(model).RenderAsync(cancellationToken: cancellationToken);
        List<string> details = [$"Plan: {model.PlanName}"];
        if (model.PeriodEndLabel is { Length: > 0 } periodEnd)
        {
            details.Add($"Active until: {periodEnd}");
        }

        var text = BuildPlainText(
            model.RecipientName,
            model.Intro,
            details,
            model.ActionLabel,
            model.ActionUrl,
            model.Footnote);
        return new OutgoingMail(to, model.Heading, text, html, MailPriority.Normal);
    }

    private static async ValueTask<OutgoingMail> RenderTransferNoticeAsync(
        TransferNoticeMail mail,
        CancellationToken cancellationToken)
    {
        var html = await TransferNotice.Create(mail).RenderAsync(cancellationToken: cancellationToken);
        List<string> details = [.. mail.Details.Select(static detail => $"{detail.Label}: {detail.Value}")];
        if (mail.Note is { Length: > 0 } note)
        {
            details.Insert(0, $"Note from the sender: {note}");
        }

        details.AddRange(mail.Links.Select(static link => $"{link.Label} {link.Url}"));
        var text = BuildPlainText(
            mail.RecipientName,
            string.Join(Environment.NewLine + Environment.NewLine, mail.Paragraphs),
            details,
            mail.ActionLabel,
            mail.ActionUrl,
            mail.Footnote);
        return new OutgoingMail(mail.To, mail.Subject, text, html, mail.Priority, mail.IdempotencyKey);
    }

    private static string ResolveRecipientName(string name, string to) =>
        name.Trim() is { Length: > 0 } trimmed ? trimmed : to;

    private static string BuildPlainText(
        string greeting,
        string intro,
        IReadOnlyList<string> details,
        string actionLabel,
        string actionUrl,
        string footnote)
    {
        List<string> lines =
        [
            $"Hi {greeting},",
            string.Empty,
            intro,
        ];
        if (details.Count > 0)
        {
            lines.Add(string.Empty);
            lines.AddRange(details);
        }

        lines.Add(string.Empty);
        lines.Add($"{actionLabel}: {actionUrl}");
        lines.Add(string.Empty);
        lines.Add(footnote);
        lines.Add(string.Empty);
        lines.Add("Support: support@terrascale.tech");
        lines.Add("Billing: https://terrascale.tech/app/billing");
        lines.Add(string.Empty);
        lines.Add("TerraScale");
        return string.Join("\r\n", lines);
    }

    private static string BuildPlainTextWithoutAction(
        string greeting,
        string intro,
        IReadOnlyList<string> details,
        string footnote)
    {
        List<string> lines =
        [
            $"Hi {greeting},",
            string.Empty,
            intro,
        ];
        if (details.Count > 0)
        {
            lines.Add(string.Empty);
            lines.AddRange(details);
        }

        lines.Add(string.Empty);
        lines.Add(footnote);
        lines.Add(string.Empty);
        lines.Add("Support: support@terrascale.tech");
        lines.Add("Billing: https://terrascale.tech/app/billing");
        lines.Add(string.Empty);
        lines.Add("TerraScale");
        return string.Join("\r\n", lines);
    }
}
