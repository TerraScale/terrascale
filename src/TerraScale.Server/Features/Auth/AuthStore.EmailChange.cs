using System.Globalization;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public readonly record struct IssuedEmailChange(string NewEmail, string Code, DateTimeOffset ExpiresAt);

public readonly union EmailChangeIssueOutcome(IssuedEmailChange, SystemValidation, SystemConflict, SystemStorageError);

public readonly record struct EmailChangeConfirmed(string OldEmail, string NewEmail);

public readonly union EmailChangeConfirmOutcome(EmailChangeConfirmed, MailTokenInvalid, SystemConflict, SystemStorageError);

public sealed partial class AuthStore
{
    public static readonly TimeSpan EmailChangeLifetime = TimeSpan.FromMinutes(10);

    private const string EmailChangeTokensCol = "email_change_tokens";
    private const int MaxEmailChangeAttempts = 5;

    private static readonly MailTokenInvalid InvalidEmailChangeCode = new("This confirmation code is invalid, expired or was already used.");

    public async ValueTask<EmailChangeIssueOutcome> IssueEmailChangeAsync(UserInfo user, string? rawNewEmail, CancellationToken cancellationToken)
    {
        if (AccountRules.NormalizeEmail(rawNewEmail) is not { } newEmail)
        {
            return new SystemValidation("Enter a valid email address.");
        }

        if (string.Equals(user.Email, config.PlatformOwnerEmail, StringComparison.OrdinalIgnoreCase))
        {
            return new SystemValidation("Change the configured platform owner before changing this email address.");
        }

        if (string.Equals(newEmail, config.PlatformOwnerEmail, StringComparison.OrdinalIgnoreCase))
        {
            return new SystemConflict("That email address is already in use.");
        }

        if (string.Equals(newEmail, user.Email, StringComparison.OrdinalIgnoreCase))
        {
            return new SystemValidation("Enter a different email address than your current one.");
        }

        var existing = await FindUserByEmailAsync(newEmail, cancellationToken);
        switch (existing)
        {
            case UserInfo:
                return new SystemConflict("That email address is already in use.");
            case SystemStorageError failure:
                return failure;
            case UserNotFound:
                break;
        }

        var revoked = await RevokeUnusedMailTokensAsync(EmailChangeTokensCol, user.Id, cancellationToken);
        if (revoked is SystemStorageError revokeFailure)
        {
            return revokeFailure;
        }

        var code = GenerateSixDigitCode();
        var now = timeProvider.GetUtcNow();
        var expiresAt = now.Add(EmailChangeLifetime);
        var payload = Payload(writer =>
        {
            writer.WriteString("code_hash", EmailChangeCodeHash(user.Id, newEmail, code));
            writer.WriteString("user_id", user.Id);
            writer.WriteString("current_email", user.Email);
            writer.WriteString("new_email", newEmail);
            writer.WriteString("expires_at", FormatTimestamp(expiresAt));
            writer.WriteNumber(FailedAttemptsField, 0L);
            writer.WriteString("created_at", FormatTimestamp(now));
        });
        var inserted = await InsertAsync(EmailChangeTokensCol, payload, cancellationToken);
        return inserted switch
        {
            StoredDocument => new IssuedEmailChange(newEmail, code, expiresAt),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            SystemStorageError s => s,
        };
    }

    public async ValueTask<EmailChangeConfirmOutcome> ConfirmEmailChangeAsync(AuthenticatedUser caller, string? rawCode, CancellationToken cancellationToken)
    {
        if (NormalizeSixDigitCode(rawCode) is not { } code)
        {
            return InvalidEmailChangeCode;
        }

        var found = await FindLatestUnusedAsync(EmailChangeTokensCol, Eq("user_id", caller.UserId), cancellationToken);
        return found switch
        {
            StoredDocument doc => await VerifyAndCommitEmailChangeAsync(doc, caller, code, cancellationToken),
            NoMatchingDocument => InvalidEmailChangeCode,
            SystemStorageError s => s,
        };
    }

    private static CreateCollectionRequest[] EmailChangeCollections() =>
    [
        new(
            EmailChangeTokensCol,
            CollectionMode.Schema,
            [
                new FieldDefinition("code_hash", FieldType.Text, Required: true, Unique: true),
                new FieldDefinition("user_id", FieldType.Ref, Required: true, RefCollection: UsersCol, OnDelete: OnDeleteAction.Cascade),
                new FieldDefinition("current_email", FieldType.Text, Required: true),
                new FieldDefinition("new_email", FieldType.Text, Required: true),
                new FieldDefinition("expires_at", FieldType.DateTime, Required: true),
                new FieldDefinition(UsedAtField, FieldType.DateTime),
                new FieldDefinition(FailedAttemptsField, FieldType.Whole, Required: true),
                new FieldDefinition("created_at", FieldType.DateTime, Required: true),
            ],
            [
                new IndexDefinition("email_change_user", ["user_id"]),
            ]),
    ];

    private async ValueTask<EmailChangeConfirmOutcome> VerifyAndCommitEmailChangeAsync(
        StoredDocument doc,
        AuthenticatedUser caller,
        string code,
        CancellationToken cancellationToken) =>
        await ReserveCodeAttemptAsync(EmailChangeTokensCol, doc, MaxEmailChangeAttempts, cancellationToken) switch
        {
            CodeAttemptReserved reserved => await VerifyReservedEmailChangeAsync(reserved, caller, code, cancellationToken),
            CodeAttemptRejected => InvalidEmailChangeCode,
            SystemStorageError s => s,
        };

    private async ValueTask<EmailChangeConfirmOutcome> VerifyReservedEmailChangeAsync(
        CodeAttemptReserved reserved,
        AuthenticatedUser caller,
        string code,
        CancellationToken cancellationToken)
    {
        var currentEmail = GetString(reserved.Document, "current_email");
        var newEmail = GetString(reserved.Document, "new_email");
        var storedHash = GetString(reserved.Document, "code_hash");
        var expectedHash = EmailChangeCodeHash(caller.UserId, newEmail, code);
        if (!FixedTimeEqualsHex(storedHash, expectedHash))
        {
            if (reserved.AttemptNumber >= MaxEmailChangeAttempts)
            {
                await MarkCodeExhaustedAsync(EmailChangeTokensCol, reserved.Document, cancellationToken);
            }

            return InvalidEmailChangeCode;
        }

        if (!TryClaim(_mailTokensInFlight, storedHash))
        {
            return InvalidEmailChangeCode;
        }

        try
        {
            return await CommitEmailChangeAsync(reserved.Document, caller, currentEmail, newEmail, storedHash, cancellationToken);
        }
        finally
        {
            Release(_mailTokensInFlight, storedHash);
        }
    }

    private async ValueTask<EmailChangeConfirmOutcome> CommitEmailChangeAsync(
        StoredDocument doc,
        AuthenticatedUser caller,
        string currentEmail,
        string newEmail,
        string codeHash,
        CancellationToken cancellationToken)
    {
        var userId = caller.UserId;
        var user = await engine.GetDocumentAsync(AuthDb, UsersCol, userId, cancellationToken: cancellationToken);
        if (user is not StoredDocument userDoc)
        {
            return user switch
            {
                DocumentNotFound => InvalidEmailChangeCode,
                EngineValidationFailure => InvalidEmailChangeCode,
                CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
                StorageFailure s => new SystemStorageError(s.Detail),
                _ => InvalidEmailChangeCode,
            };
        }

        if (string.Equals(currentEmail, config.PlatformOwnerEmail, StringComparison.OrdinalIgnoreCase)
            || string.Equals(newEmail, config.PlatformOwnerEmail, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(GetString(userDoc, "email"), currentEmail, StringComparison.OrdinalIgnoreCase))
        {
            return InvalidEmailChangeCode;
        }

        var existing = await FindUserByEmailAsync(newEmail, cancellationToken);
        switch (existing)
        {
            case UserInfo:
                return new SystemConflict("That email address is already in use.");
            case SystemStorageError failure:
                return failure;
            case UserNotFound:
                break;
        }

        var redemption = new Redemption(RedemptionKind.EmailChange, codeHash, userId, newEmail, null, ParseExpiry(doc));
        TransactionOperation[] operations =
        [
            new(
                TransactionOpKind.Update,
                EmailChangeTokensCol,
                doc.Id,
                Payload(writer => writer.WriteString(UsedAtField, FormatTimestamp(timeProvider.GetUtcNow())))),
            new(
                TransactionOpKind.Update,
                UsersCol,
                userId,
                Payload(writer =>
                {
                    writer.WriteString("email", newEmail);
                    writer.WriteBoolean("email_verified", true);
                })),
            ledger.Redeem(redemption),
            ledger.CutUserCredentials(userId, caller.SessionId, null),
        ];

        var committed = await engine.ExecuteTransactionAsync(AuthDb, new TransactionRequest(operations), cancellationToken);
        return committed switch
        {
            TransactionResponse => await ConfirmSingleEmailChangeAsync(codeHash, currentEmail, newEmail, cancellationToken),
            DocumentNotFound => InvalidEmailChangeCode,
            UniqueConstraintFailure u => await HandleEmailChangeConflictAsync(redemption, u.Detail, cancellationToken),
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure st => new SystemStorageError(st.Detail),
        };
    }

    private async ValueTask<EmailChangeConfirmOutcome> ConfirmSingleEmailChangeAsync(
        string codeHash,
        string oldEmail,
        string newEmail,
        CancellationToken cancellationToken)
    {
        var reuse = await ledger.ResolveReuseAsync(codeHash, cancellationToken);
        return reuse switch
        {
            SingleRedemption => new EmailChangeConfirmed(oldEmail, newEmail),
            ReuseDetected => InvalidEmailChangeCode,
            SystemStorageError s => s,
        };
    }

    private async ValueTask<EmailChangeConfirmOutcome> HandleEmailChangeConflictAsync(
        Redemption redemption,
        string detail,
        CancellationToken cancellationToken)
    {
        var replay = await ledger.ResolveReplayAsync([redemption], cancellationToken);
        return replay switch
        {
            ReuseDetected => InvalidEmailChangeCode,
            NoReplay => new SystemConflict("That email address is already in use."),
            SystemStorageError s => s,
        };
    }

    private string EmailChangeCodeHash(string userId, string newEmail, string code) =>
        crypto.HashToken($"email-change:{userId}:{newEmail}:{code}");
}
