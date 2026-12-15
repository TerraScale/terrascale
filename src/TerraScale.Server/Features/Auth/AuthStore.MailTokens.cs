using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public readonly record struct IssuedMailToken(string Token, DateTimeOffset ExpiresAt);

public readonly union MailTokenIssueOutcome(IssuedMailToken, SystemStorageError);

public readonly record struct MailTokenInvalid(string Reason);

public readonly record struct EmailVerificationConsumed(string UserId, bool FirstVerification, string? KeepSessionId);

public readonly union EmailVerifyOutcome(EmailVerificationConsumed, MailTokenInvalid, SystemStorageError);

public readonly record struct PasswordResetConsumed(string UserId, string Email, bool FirstVerification);

public readonly union PasswordResetOutcome(PasswordResetConsumed, MailTokenInvalid, SystemValidation, AuthBusy, SystemStorageError);

public readonly union AuthUserByEmailOutcome(UserInfo, UserNotFound, SystemStorageError);

public sealed partial class AuthStore
{
    public static readonly TimeSpan EmailVerificationLifetime = TimeSpan.FromHours(24);
    public static readonly TimeSpan PasswordResetLifetime = TimeSpan.FromHours(1);

    private const string EmailVerificationTokensCol = "email_verification_tokens";
    private const string PasswordResetTokensCol = "password_reset_tokens";
    private const string UsedAtField = "used_at";
    private const int MailTokenBytes = 32;
    private const int MailTokenLength = 43;

    private static readonly MailTokenInvalid InvalidMailToken = new("This link is invalid, expired or was already used.");

    private readonly HashSet<string> _mailTokensInFlight = new(StringComparer.Ordinal);
    private readonly Lock _inFlightGate = new();

    private readonly record struct MailTokenCommitted(bool WasUnverified);

    private readonly union MailTokenCommitOutcome(MailTokenCommitted, MailTokenInvalid, SystemStorageError);

    private readonly union MailTokenUserOutcome(StoredDocument, MailTokenInvalid, SystemStorageError);

    public async ValueTask<AuthUserByEmailOutcome> FindUserByEmailAsync(string normalizedEmail, CancellationToken cancellationToken)
    {
        var found = await FindOneAsync(UsersCol, Eq("email", normalizedEmail), cancellationToken);
        return found switch
        {
            StoredDocument doc => await UnlessDeletedAsync(doc, normalizedEmail, cancellationToken),
            NoMatchingDocument => new UserNotFound(normalizedEmail),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<AuthUserByEmailOutcome> UnlessDeletedAsync(StoredDocument doc, string normalizedEmail, CancellationToken cancellationToken)
    {
        var deleted = await ledger.IsUserDeletedAsync(doc.Id, cancellationToken);
        return deleted switch
        {
            bool gone when gone => new UserNotFound(normalizedEmail),
            bool => SystemStore.ToUserInfo(doc),
            SystemStorageError s => s,
        };
    }

    public ValueTask<MailTokenIssueOutcome> IssueEmailVerificationTokenAsync(UserInfo user, CancellationToken cancellationToken) =>
        IssueMailTokenAsync(EmailVerificationTokensCol, user, EmailVerificationLifetime, revokePrevious: true, cancellationToken);

    public ValueTask<MailTokenIssueOutcome> IssuePasswordResetTokenAsync(UserInfo user, CancellationToken cancellationToken) =>
        IssueMailTokenAsync(PasswordResetTokensCol, user, PasswordResetLifetime, revokePrevious: false, cancellationToken);

    public async ValueTask<EmailVerifyOutcome> VerifyEmailAsync(string? token, AuthenticatedUser? caller, CancellationToken cancellationToken)
    {
        if (!IsWellFormedMailToken(token))
        {
            return InvalidMailToken;
        }

        var tokenHash = crypto.HashToken(token);
        if (!TryClaim(_mailTokensInFlight, tokenHash))
        {
            return InvalidMailToken;
        }

        try
        {
            var found = await FindRedeemableAsync(EmailVerificationTokensCol, tokenHash, cancellationToken);
            return found switch
            {
                StoredDocument doc => await CommitVerificationAsync(doc, caller, cancellationToken),
                MailTokenInvalid invalid => invalid,
                SystemStorageError s => s,
            };
        }
        finally
        {
            Release(_mailTokensInFlight, tokenHash);
        }
    }

    public async ValueTask<PasswordResetOutcome> ResetPasswordAsync(string? token, string? newPassword, CancellationToken cancellationToken)
    {
        if (AccountRules.ValidNewPassword(newPassword) is not { } password)
        {
            return new SystemValidation(AccountRules.NewPasswordError);
        }

        if (!IsWellFormedMailToken(token))
        {
            return InvalidMailToken;
        }

        var tokenHash = crypto.HashToken(token);
        if (!TryClaim(_mailTokensInFlight, tokenHash))
        {
            return InvalidMailToken;
        }

        try
        {
            var found = await FindRedeemableAsync(PasswordResetTokensCol, tokenHash, cancellationToken);
            return found switch
            {
                StoredDocument doc => await HashAndResetAsync(doc, password, cancellationToken),
                MailTokenInvalid invalid => invalid,
                SystemStorageError s => s,
            };
        }
        finally
        {
            Release(_mailTokensInFlight, tokenHash);
        }
    }

    private static CreateCollectionRequest[] MailTokenCollections() =>
        [MailTokenCollection(EmailVerificationTokensCol), MailTokenCollection(PasswordResetTokensCol)];

    private static CreateCollectionRequest MailTokenCollection(string name) =>
        new(
            name,
            CollectionMode.Schema,
            [
                new FieldDefinition("token_hash", FieldType.Text, Required: true, Unique: true),
                new FieldDefinition("user_id", FieldType.Ref, Required: true, RefCollection: UsersCol, OnDelete: OnDeleteAction.Cascade),
                new FieldDefinition("email", FieldType.Text, Required: true),
                new FieldDefinition("expires_at", FieldType.DateTime, Required: true),
                new FieldDefinition(UsedAtField, FieldType.DateTime),
                new FieldDefinition("created_at", FieldType.DateTime, Required: true),
            ]);

    private static bool IsWellFormedMailToken([NotNullWhen(true)] string? token) =>
        token is { Length: MailTokenLength } && token.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private async ValueTask<EmailVerifyOutcome> CommitVerificationAsync(StoredDocument doc, AuthenticatedUser? caller, CancellationToken cancellationToken)
    {
        var userId = GetString(doc, "user_id");
        var keepSessionId = caller is { } session && string.Equals(session.UserId, userId, StringComparison.Ordinal) ? session.SessionId : null;
        var committed = await CommitMailTokenAsync(
            EmailVerificationTokensCol,
            doc,
            Payload(writer => writer.WriteBoolean("email_verified", true)),
            newPasswordHash: null,
            keepSessionId,
            cancellationToken);
        return committed switch
        {
            MailTokenCommitted done => new EmailVerificationConsumed(userId, done.WasUnverified, keepSessionId),
            MailTokenInvalid invalid => invalid,
            SystemStorageError failure => failure,
        };
    }

    private async ValueTask<MailTokenIssueOutcome> IssueMailTokenAsync(
        string collection,
        UserInfo user,
        TimeSpan lifetime,
        bool revokePrevious,
        CancellationToken cancellationToken)
    {
        if (revokePrevious)
        {
            var revoked = await RevokeUnusedMailTokensAsync(collection, user.Id, cancellationToken);
            if (revoked is SystemStorageError revokeFailure)
            {
                return revokeFailure;
            }
        }

        var token = crypto.GenerateUrlSafeToken(MailTokenBytes);
        var now = timeProvider.GetUtcNow();
        var expiresAt = now.Add(lifetime);
        var payload = Payload(writer =>
        {
            writer.WriteString("token_hash", crypto.HashToken(token));
            writer.WriteString("user_id", user.Id);
            writer.WriteString("email", user.Email);
            writer.WriteString("expires_at", FormatTimestamp(expiresAt));
            writer.WriteString("created_at", FormatTimestamp(now));
        });
        var inserted = await InsertAsync(collection, payload, cancellationToken);
        return inserted switch
        {
            StoredDocument => new IssuedMailToken(token, expiresAt),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            SystemStorageError s => s,
        };
    }

    private ValueTask<PurgeOutcome> RevokeUnusedMailTokensAsync(string collection, string userId, CancellationToken cancellationToken) =>
        PurgeByFilterAsync(
            collection,
            new FilterNode(FilterOperator.And, Children: [Eq("user_id", userId), new FilterNode(FilterOperator.IsNull, UsedAtField)]),
            cancellationToken);

    private async ValueTask<MailTokenUserOutcome> FindRedeemableAsync(string collection, string tokenHash, CancellationToken cancellationToken)
    {
        var found = await FindOneAsync(collection, Eq("token_hash", tokenHash), cancellationToken);
        return found switch
        {
            StoredDocument doc when GetOptionalString(doc, UsedAtField) is not null || IsExpired(doc) => InvalidMailToken,
            StoredDocument doc => doc,
            NoMatchingDocument => InvalidMailToken,
            SystemStorageError s => s,
        };
    }

    private async ValueTask<PasswordResetOutcome> HashAndResetAsync(StoredDocument tokenDoc, string newPassword, CancellationToken cancellationToken)
    {
        var hashed = await crypto.HashPasswordAsync(newPassword, cancellationToken);
        return hashed switch
        {
            string hash => await CommitResetAsync(tokenDoc, hash, cancellationToken),
            PasswordWorkBusy busy => new AuthBusy(busy.RetryAfter),
        };
    }

    private async ValueTask<PasswordResetOutcome> CommitResetAsync(StoredDocument tokenDoc, string hash, CancellationToken cancellationToken)
    {
        var userId = GetString(tokenDoc, "user_id");
        var committed = await CommitMailTokenAsync(
            PasswordResetTokensCol,
            tokenDoc,
            Payload(writer =>
            {
                writer.WriteString("password_hash", hash);
                writer.WriteBoolean("email_verified", true);
                writer.WriteNumber(SystemStore.FailedLoginAttemptsField, 0L);
                writer.WriteNull(SystemStore.LoginLockedUntilField);
            }),
            hash,
            keepSessionId: null,
            cancellationToken);
        return committed switch
        {
            MailTokenCommitted done => await RevokeRemainingResetTokensAsync(userId, GetString(tokenDoc, "email"), done.WasUnverified, cancellationToken),
            MailTokenInvalid invalid => invalid,
            SystemStorageError s => s,
        };
    }

    private async ValueTask<PasswordResetOutcome> RevokeRemainingResetTokensAsync(string userId, string email, bool firstVerification, CancellationToken cancellationToken)
    {
        var revoked = await RevokeUnusedMailTokensAsync(PasswordResetTokensCol, userId, cancellationToken);
        return revoked switch
        {
            int => new PasswordResetConsumed(userId, email, firstVerification),
            SystemStorageError => new PasswordResetConsumed(userId, email, firstVerification),
        };
    }

    private async ValueTask<MailTokenCommitOutcome> CommittedUnlessReusedAsync(string tokenHash, bool reset, bool wasUnverified, CancellationToken cancellationToken)
    {
        var reuse = await ledger.ResolveReuseAsync(tokenHash, cancellationToken);
        return reuse switch
        {
            ReuseDetected when reset => new MailTokenInvalid("This reset link was already used on another server, so both new passwords were blocked and every session was signed out. Request a new reset link."),
            ReuseDetected => new MailTokenCommitted(wasUnverified),
            SingleRedemption => new MailTokenCommitted(wasUnverified),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<MailTokenCommitOutcome> CommitMailTokenAsync(
        string collection,
        StoredDocument tokenDoc,
        JsonElement userPatch,
        string? newPasswordHash,
        string? keepSessionId,
        CancellationToken cancellationToken)
    {
        var userId = GetString(tokenDoc, "user_id");
        var user = await engine.GetDocumentAsync(AuthDb, UsersCol, userId, cancellationToken: cancellationToken);
        var wasUnverified = user is StoredDocument existing && !GetOptionalBool(existing, "email_verified");
        var mismatch = user switch
        {
            StoredDocument doc => string.Equals(GetString(doc, "email"), GetString(tokenDoc, "email"), StringComparison.OrdinalIgnoreCase)
                ? (MailTokenCommitOutcome?)null
                : new MailTokenInvalid("This link was issued for a different email address."),
            DocumentNotFound => InvalidMailToken,
            EngineValidationFailure => InvalidMailToken,
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
        if (mismatch is { } stop)
        {
            return stop;
        }

        var deleted = await ledger.IsUserDeletedAsync(userId, cancellationToken);
        if (deleted is not false)
        {
            return deleted switch
            {
                bool => InvalidMailToken,
                SystemStorageError s => s,
            };
        }

        var tokenHash = GetString(tokenDoc, "token_hash");
        var reset = newPasswordHash is not null;
        var oldHash = user is StoredDocument current ? GetOptionalString(current, "password_hash") : null;
        var redemption = new Redemption(
            reset ? RedemptionKind.PasswordReset : RedemptionKind.EmailVerification,
            tokenHash,
            userId,
            userId,
            ledger.CredentialFingerprint(newPasswordHash),
            ParseExpiry(tokenDoc));
        List<TransactionOperation> operations =
        [
            new TransactionOperation(
                TransactionOpKind.Update,
                collection,
                tokenDoc.Id,
                Payload(writer => writer.WriteString(UsedAtField, FormatTimestamp(timeProvider.GetUtcNow())))),
            new TransactionOperation(TransactionOpKind.Update, UsersCol, userId, userPatch),
            ledger.Redeem(redemption),
        ];
        if (reset)
        {
            operations.Add(ledger.CutUserCredentials(userId, null, ledger.CredentialFingerprint(oldHash)));
        }
        else if (wasUnverified)
        {
            operations.Add(ledger.CutUserCredentials(userId, keepSessionId, null));
        }

        var committed = await engine.ExecuteTransactionAsync(AuthDb, new TransactionRequest(operations), cancellationToken);
        return committed switch
        {
            TransactionResponse => await CommittedUnlessReusedAsync(tokenHash, reset, wasUnverified, cancellationToken),
            DocumentNotFound => InvalidMailToken,
            UniqueConstraintFailure u => await RejectReplayedMailTokenAsync(redemption, u.Detail, cancellationToken),
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure st => new SystemStorageError(st.Detail),
        };
    }

    private async ValueTask<MailTokenCommitOutcome> RejectReplayedMailTokenAsync(Redemption redemption, string detail, CancellationToken cancellationToken)
    {
        var replay = await ledger.ResolveReplayAsync([redemption], cancellationToken);
        return replay switch
        {
            NoReplay => new SystemStorageError(detail),
            ReuseDetected when redemption.Kind == RedemptionKind.PasswordReset => new MailTokenInvalid("This reset link was already used, so every session was signed out and the password it set was blocked. Request a new reset link."),
            ReuseDetected => InvalidMailToken,
            SystemStorageError s => s,
        };
    }

    private bool TryClaim(HashSet<string> inFlight, string key)
    {
        lock (_inFlightGate)
        {
            return inFlight.Add(key);
        }
    }

    private void Release(HashSet<string> inFlight, string key)
    {
        lock (_inFlightGate)
        {
            inFlight.Remove(key);
        }
    }

    private DateTimeOffset ParseExpiry(StoredDocument doc) =>
        DateTimeOffset.TryParse(GetOptionalString(doc, "expires_at"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var expiresAt)
            ? expiresAt
            : timeProvider.GetUtcNow();
}
