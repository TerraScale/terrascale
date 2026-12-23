using TerraScale.Engine.Query;
using TerraScale.Server.Features.Auth;
using TerraScale.Ui.Runtime;

namespace TerraScale.Server.Infrastructure;

public sealed partial class SystemStore
{
    private const string WrongCurrentPasswordMessage = "The current password is incorrect.";

    public async ValueTask<PasswordCheckOutcome> CheckPasswordAsync(string userId, string? password, CancellationToken cancellationToken)
    {
        var user = await LoadUserDocAsync(userId, cancellationToken);
        return user switch
        {
            StoredDocument doc when GetOptionalString(doc, "password_hash") is not { Length: > 0 } => new PasswordNotSet(userId),
            StoredDocument doc => await VerifyCountedPasswordAsync(doc, password, cancellationToken),
            UserNotFound missing => missing,
            SystemStorageError s => s,
        };
    }

    public async ValueTask<UserSessionIssueOutcome> IssueSessionForUserAsync(string userId, string sessionId, SignInClient client, CancellationToken cancellationToken)
    {
        var user = await LoadUserDocAsync(userId, cancellationToken);
        return user switch
        {
            StoredDocument doc => await IssueSessionDocAsync(ToUserInfo(doc), GetOptionalString(doc, "password_hash"), sessionId, client, cancellationToken) switch
            {
                AuthResponse auth => auth,
                SystemStorageError s => s,
            },
            UserNotFound missing => missing,
            SystemStorageError s => s,
        };
    }

    private async ValueTask<PasswordCheckOutcome> VerifyCountedPasswordAsync(StoredDocument doc, string? password, CancellationToken cancellationToken)
    {
        if (password is not { Length: > 0 and <= MaxPasswordLength } candidate)
        {
            return new WrongPassword(WrongCurrentPasswordMessage);
        }

        var turn = await authFailures.EnterAsync(doc.Id, FailureScope.Login, cancellationToken);
        return turn switch
        {
            FailureTurn open => await VerifyInCountedTurnAsync(open, doc, candidate, cancellationToken),
            FailureLocked locked => new AccountLocked(locked.RetryAt),
            FailureTurnBusy busy => new AuthThrottled(busy.RetryAfter),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<PasswordCheckOutcome> VerifyInCountedTurnAsync(FailureTurn turn, StoredDocument doc, string candidate, CancellationToken cancellationToken)
    {
        await using (turn)
        {
            var verified = await crypto.VerifyPasswordAsync(GetString(doc, "password_hash"), candidate, cancellationToken);
            return verified switch
            {
                bool matched when matched => await AcceptUnlessRetiredAsync(doc, cancellationToken),
                bool => CountedWrongPassword(await turn.RecordFailureAsync(cancellationToken)),
                PasswordWorkBusy busy => new AuthBusy(busy.RetryAfter),
            };
        }
    }

    private static PasswordCheckOutcome CountedWrongPassword(FailureStateOutcome recorded) => recorded switch
    {
        FailureState { RetryAt: { } retryAt } => new AccountLocked(retryAt),
        FailureState => new WrongPassword(WrongCurrentPasswordMessage),
        SystemStorageError s => s,
    };
}
