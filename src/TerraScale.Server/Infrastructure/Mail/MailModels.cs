namespace TerraScale.Server.Infrastructure.Mail;

public sealed record OutgoingMail(string To, string Subject, string Text, string Html);

public sealed record CapturedMail(string To, string Subject, string Text, string Html, DateTimeOffset SentAt);

public readonly record struct MailSent(string To);

public readonly record struct MailDisabled(string Reason);

public readonly record struct MailRejected(string Reason);

public readonly record struct MailFailed(string Reason);

public readonly union MailSendOutcome(MailSent, MailDisabled, MailRejected, MailFailed);
