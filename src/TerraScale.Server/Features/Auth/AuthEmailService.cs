using TerraScale.Server.Infrastructure;
using TerraScale.Server.Infrastructure.Mail;

namespace TerraScale.Server.Features.Auth;

public readonly record struct AuthEmailQueued(DateTimeOffset ExpiresAt);

public readonly record struct AuthEmailUnavailable(string Reason);

public readonly union AuthEmailOutcome(AuthEmailQueued, AuthEmailUnavailable, SystemStorageError);

public sealed class AuthEmailService(AuthStore authStore, AuthMailContent content, MailOutbox outbox)
{
    public bool IsEnabled => outbox.IsConfigured;

    public async ValueTask<AuthEmailOutcome> SendVerificationAsync(UserInfo user, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (!IsEnabled)
        {
            return Disabled;
        }

        var issued = await authStore.IssueEmailVerificationTokenAsync(user, cancellationToken);
        return issued switch
        {
            IssuedMailToken token => await EnqueueAsync(
                await content.VerificationAsync(user.Email, user.Name, token.Token, cancellationToken),
                token.ExpiresAt,
                cancellationToken),
            SystemStorageError s => s,
        };
    }

    public async ValueTask<AuthEmailOutcome> SendPasswordResetAsync(UserInfo user, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (!IsEnabled)
        {
            return Disabled;
        }

        var issued = await authStore.IssuePasswordResetTokenAsync(user, cancellationToken);
        return issued switch
        {
            IssuedMailToken token => await EnqueueAsync(
                await content.PasswordResetAsync(user.Email, user.Name, token.Token, cancellationToken),
                token.ExpiresAt,
                cancellationToken),
            SystemStorageError s => s,
        };
    }

    private static AuthEmailUnavailable Disabled => new("Email delivery is not configured on this node.");

    private async ValueTask<AuthEmailOutcome> EnqueueAsync(
        OutgoingMail mail,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken) =>
        await outbox.EnqueueAsync(mail, cancellationToken) switch
        {
            MailEnqueued => new AuthEmailQueued(expiresAt),
            MailQueueUnavailable unavailable => new AuthEmailUnavailable(unavailable.Reason),
        };
}
