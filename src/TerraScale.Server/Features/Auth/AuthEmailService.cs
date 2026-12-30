using TerraScale.Server.Features.Projects.Members;
using TerraScale.Server.Infrastructure;
using TerraScale.Server.Infrastructure.Mail;

namespace TerraScale.Server.Features.Auth;

public readonly record struct AuthEmailQueued(DateTimeOffset ExpiresAt);

public readonly record struct AuthEmailUnavailable(string Reason);

public readonly union AuthEmailOutcome(AuthEmailQueued, AuthEmailUnavailable, SystemStorageError);

public sealed class AuthEmailService(AuthStore authStore, AuthMailContent content, MailOutbox outbox, MemberCredentialOffboarding credentials)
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

    public async ValueTask<AuthEmailOutcome> SendPasswordResetAsync(UserInfo user, Guid? flow, CancellationToken cancellationToken)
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
                await content.PasswordResetAsync(user.Email, user.Name, token.Token, flow, await EndsKeysAsync(user, cancellationToken), cancellationToken),
                token.ExpiresAt,
                cancellationToken),
            SystemStorageError s => s,
        };
    }

    public async ValueTask<AuthEmailOutcome> SendLoginCodeAsync(UserInfo user, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (!IsEnabled)
        {
            return Disabled;
        }

        var issued = await authStore.IssueLoginCodeAsync(user, cancellationToken);
        return issued switch
        {
            IssuedLoginCode code => await EnqueueAsync(
                await content.SignInCodeAsync(user.Email, user.Name, code.Code, await EndsKeysAsync(user, cancellationToken), cancellationToken),
                code.ExpiresAt,
                cancellationToken),
            SystemStorageError s => s,
        };
    }

    public async ValueTask<AuthEmailOutcome> SendMagicLinkAsync(UserInfo user, Guid? flow, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (!IsEnabled)
        {
            return Disabled;
        }

        var issued = await authStore.IssueMagicLinkTokenAsync(user, cancellationToken);
        return issued switch
        {
            IssuedMailToken token => await EnqueueAsync(
                await content.MagicLinkAsync(user.Email, user.Name, token.Token, flow, await EndsKeysAsync(user, cancellationToken), cancellationToken),
                token.ExpiresAt,
                cancellationToken),
            SystemStorageError s => s,
        };
    }

    public async ValueTask<AuthEmailOutcome> SendEmailChangeAsync(
        UserInfo user,
        string newEmail,
        string code,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (!IsEnabled)
        {
            return Disabled;
        }

        var codeResult = await EnqueueAsync(
            await content.EmailChangeCodeAsync(newEmail, user.Name, newEmail, code, cancellationToken),
            expiresAt,
            cancellationToken);
        if (codeResult is not AuthEmailQueued)
        {
            return codeResult;
        }

        _ = await outbox.EnqueueAsync(
            await content.EmailChangeNoticeAsync(user.Email, user.Name, newEmail, cancellationToken),
            cancellationToken);
        return codeResult;
    }

    private static AuthEmailUnavailable Disabled => new("Email delivery is not configured on this node.");

    private async ValueTask<bool> EndsKeysAsync(UserInfo user, CancellationToken cancellationToken) =>
        !user.EmailVerified && await credentials.HasApiKeysAsync(user.Id, cancellationToken);

    private async ValueTask<AuthEmailOutcome> EnqueueAsync(
        OutgoingMail mail,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken) =>
        await outbox.EnqueueAsync(mail with { ExpiresAt = expiresAt }, cancellationToken) switch
        {
            MailEnqueued => new AuthEmailQueued(expiresAt),
            MailQueueUnavailable unavailable => new AuthEmailUnavailable(unavailable.Reason),
        };
}
