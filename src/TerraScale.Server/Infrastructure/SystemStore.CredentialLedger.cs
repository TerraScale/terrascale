using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Auth;

namespace TerraScale.Server.Infrastructure;

public sealed partial class SystemStore
{
    public const string RetiredPasswordMessage = "Invalid email or password. If you recently reset or changed your password, reset it again.";

    private async ValueTask<AccountLoginOutcome> AdmitUnlessRetiredAsync(StoredDocument userDoc, string passwordHash, CancellationToken cancellationToken)
    {
        var retired = await authLedger.IsCredentialRetiredAsync(userDoc.Id, authLedger.CredentialFingerprint(passwordHash), cancellationToken);
        return retired switch
        {
            bool stale when stale => new SystemValidation(RetiredPasswordMessage),
            bool => await ClearLoginFailuresAsync(userDoc, cancellationToken),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<PasswordCheckOutcome> AcceptUnlessRetiredAsync(StoredDocument userDoc, CancellationToken cancellationToken)
    {
        var retired = await authLedger.IsCredentialRetiredAsync(userDoc.Id, authLedger.CredentialFingerprint(GetOptionalString(userDoc, "password_hash")), cancellationToken);
        return retired switch
        {
            bool stale when stale => new WrongPassword("This password was replaced. Reset your password to continue."),
            bool => new PasswordAccepted(userDoc.Id),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<PasswordChangeOutcome> ReplacePasswordHashAsync(
        string userId,
        string oldHash,
        string newHash,
        string? currentToken,
        CancellationToken cancellationToken)
    {
        var keep = await KeptSessionIdAsync(currentToken is { Length: > 0 } token ? crypto.HashToken(token) : null, cancellationToken);
        if (keep is SystemStorageError keepFailure)
        {
            return keepFailure;
        }

        var committed = await engine.ExecuteTransactionAsync(
            SystemDb,
            new TransactionRequest(
            [
                new TransactionOperation(
                    TransactionOpKind.Update,
                    UsersCol,
                    userId,
                    BuildJson(new Dictionary<string, object?>
                    {
                        ["password_hash"] = newHash,
                        [FailedLoginAttemptsField] = 0L,
                        [LoginLockedUntilField] = null,
                    })),
                authLedger.CutUserCredentials(userId, keep is string keptId ? keptId : null, authLedger.CredentialFingerprint(oldHash)),
            ]),
            cancellationToken);
        return committed switch
        {
            TransactionResponse => await RevokeOtherSessionsAfterPasswordChangeAsync(userId, currentToken, cancellationToken),
            DocumentNotFound => new UserNotFound(userId),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }
}
