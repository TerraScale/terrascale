namespace TerraScale.Server.Infrastructure.Mail;

public enum MailPriority
{
    High = 0,
    Normal = 1,
    Bulk = 2,
}

public enum MailRoutingStrategy
{
    Failover = 0,
    RoundRobin = 1,
}

public enum MailBannerTone
{
    Brand = 0,
    Success = 1,
    Warning = 2,
    Neutral = 3,
}

public sealed record OutgoingMail(
    string To,
    string Subject,
    string Text,
    string Html,
    MailPriority Priority = MailPriority.Normal,
    string? IdempotencyKey = null,
    DateTimeOffset? ExpiresAt = null);

public sealed record CapturedMail(string To, string Subject, string Text, string Html, DateTimeOffset SentAt);

public readonly record struct MailSent(string To, string Provider);

public readonly record struct MailDisabled(string Reason);

public readonly record struct MailRejected(string Reason, bool ProviderSide = false);

public readonly record struct MailAcceptanceUnconfirmed(string Reason);

public readonly record struct MailTransientFailure(string Reason, TimeSpan? RetryAfter = null);

public readonly union MailSendOutcome(MailSent, MailDisabled, MailRejected, MailAcceptanceUnconfirmed, MailTransientFailure);

public readonly record struct MailEnqueued(string Id);

public readonly record struct MailQueueUnavailable(string Reason);

public readonly union MailEnqueueOutcome(MailEnqueued, MailQueueUnavailable);

public sealed record MailProviderHealth(
    string Name,
    bool CircuitOpen,
    DateTimeOffset? CircuitOpenUntil,
    long Delivered,
    long Failed);

public sealed record MailLayoutModel(
    string Title,
    string Preheader,
    string BadgeText,
    MailBannerTone Tone,
    string Footnote);

public sealed record VerifyEmailMail(string To, string RecipientName, string VerifyUrl);

public sealed record PasswordResetMail(string To, string RecipientName, string ResetUrl);

public sealed record SignInCodeMail(string To, string RecipientName, string Code)
{
    public const string EndsKeysNote = "Signing in verifies your email address. API keys you already made stop working.";

    public bool EndsKeys { get; init; }
}

public sealed record MagicLinkMail(string To, string RecipientName, string SignInUrl);

public sealed record EmailChangeCodeMail(string To, string RecipientName, string NewEmail, string Code);

public sealed record EmailChangeNoticeMail(string To, string RecipientName, string NewEmail);

public sealed record ProjectInviteMail(
    string To,
    string ProjectName,
    string InviterEmail,
    string Role,
    string AcceptUrl);

public sealed record PlanActivatedMail(string To, string RecipientName, string PlanName, string BillingUrl);

public sealed record RequestThresholdMail(string To, string RecipientName, string PlanName, string Period, int Percent, long Used, long Limit, string BillingUrl)
{
    public string? ProjectId { get; init; }

    public string? ProjectName { get; init; }

    public bool PlatformOwned { get; init; }

    public bool Storage { get; init; }

    public string PlanSlug { get; init; } = string.Empty;
}

public sealed record PaymentFailedMail(string To, string RecipientName, string PlanName, string BillingUrl);

public sealed record CancellationScheduledMail(
    string To,
    string RecipientName,
    string PlanName,
    DateTimeOffset? PeriodEnd,
    string BillingUrl);

public sealed record SubscriptionEndedMail(string To, string RecipientName, string PlanName, string BillingUrl);

public sealed record BillingNoticeSliceModel(
    string Heading,
    string Preheader,
    string BadgeText,
    MailBannerTone Tone,
    string RecipientName,
    string Intro,
    string PlanName,
    string? PeriodEndLabel,
    string ActionLabel,
    string ActionUrl,
    string Footnote);

public readonly union TransactionalMail(
    VerifyEmailMail,
    PasswordResetMail,
    SignInCodeMail,
    MagicLinkMail,
    EmailChangeCodeMail,
    EmailChangeNoticeMail,
    ProjectInviteMail,
    PlanActivatedMail,
    RequestThresholdMail,
    PaymentFailedMail,
    CancellationScheduledMail,
    SubscriptionEndedMail,
    TransferNoticeMail);
