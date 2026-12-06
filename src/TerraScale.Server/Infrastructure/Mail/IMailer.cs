namespace TerraScale.Server.Infrastructure.Mail;

public interface IMailer
{
    bool IsConfigured { get; }

    ValueTask<MailSendOutcome> SendAsync(OutgoingMail mail, CancellationToken cancellationToken);
}
