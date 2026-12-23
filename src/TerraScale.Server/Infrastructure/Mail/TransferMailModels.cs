namespace TerraScale.Server.Infrastructure.Mail;

public sealed record TransferMailDetail(string Label, string Value);

public sealed record TransferMailLink(string Label, string Url);

public sealed record TransferNoticeMail(
    string To,
    string Subject,
    string Heading,
    string Preheader,
    string BadgeText,
    MailBannerTone Tone,
    string RecipientName,
    IReadOnlyList<string> Paragraphs,
    IReadOnlyList<TransferMailDetail> Details,
    string? Note,
    string ActionLabel,
    string ActionUrl,
    IReadOnlyList<TransferMailLink> Links,
    string Footnote,
    MailPriority Priority = MailPriority.Normal,
    string? IdempotencyKey = null);
