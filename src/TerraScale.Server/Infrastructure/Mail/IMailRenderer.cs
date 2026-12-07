namespace TerraScale.Server.Infrastructure.Mail;

public interface IMailRenderer
{
    ValueTask<OutgoingMail> RenderAsync(TransactionalMail mail, CancellationToken cancellationToken);
}
