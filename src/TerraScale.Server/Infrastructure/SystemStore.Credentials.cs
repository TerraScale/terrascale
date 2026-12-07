using TerraScale.Engine.Query;
using TerraScale.Server.Features.Auth;

namespace TerraScale.Server.Infrastructure;

public sealed partial class SystemStore
{
    public async ValueTask<PasswordCheckOutcome> CheckPasswordAsync(string userId, string? password, CancellationToken cancellationToken)
    {
        var user = await LoadUserDocAsync(userId, cancellationToken);
        return user switch
        {
            StoredDocument doc when GetOptionalString(doc, "password_hash") is not { Length: > 0 } => new PasswordNotSet(userId),
            StoredDocument doc => await VerifyStoredPasswordAsync(doc, password, cancellationToken),
            UserNotFound missing => missing,
            SystemStorageError s => s,
        };
    }

    public async ValueTask<UserSessionIssueOutcome> IssueSessionForUserAsync(string userId, string sessionId, CancellationToken cancellationToken)
    {
        var user = await LoadUserDocAsync(userId, cancellationToken);
        return user switch
        {
            StoredDocument doc => await IssueSessionDocAsync(ToUserInfo(doc), GetOptionalString(doc, "password_hash"), sessionId, cancellationToken) switch
            {
                AuthResponse auth => auth,
                SystemStorageError s => s,
            },
            UserNotFound missing => missing,
            SystemStorageError s => s,
        };
    }

    private async ValueTask<PasswordCheckOutcome> VerifyStoredPasswordAsync(StoredDocument doc, string? password, CancellationToken cancellationToken)
    {
        if (password is not { Length: > 0 and <= MaxPasswordLength } candidate)
        {
            return new WrongPassword("The current password is incorrect.");
        }

        var verified = await crypto.VerifyPasswordAsync(GetString(doc, "password_hash"), candidate, cancellationToken);
        return verified switch
        {
            bool matched when matched => await AcceptUnlessRetiredAsync(doc, cancellationToken),
            bool => new WrongPassword("The current password is incorrect."),
            PasswordWorkBusy busy => new AuthBusy(busy.RetryAfter),
        };
    }
}
