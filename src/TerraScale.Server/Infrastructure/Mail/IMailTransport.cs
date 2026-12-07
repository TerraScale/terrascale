namespace TerraScale.Server.Infrastructure.Mail;

public interface IMailTransport
{
    string Name { get; }

    bool IsConfigured { get; }

    ValueTask<MailSendOutcome> SendAsync(OutgoingMail mail, CancellationToken cancellationToken);
}
