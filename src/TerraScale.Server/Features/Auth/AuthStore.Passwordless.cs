using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public readonly record struct IssuedLoginCode(string Code, DateTimeOffset ExpiresAt);

public readonly union LoginCodeIssueOutcome(IssuedLoginCode, SystemStorageError);

public readonly record struct PasswordlessSignInConsumed(UserInfo User, bool FirstVerification);

public readonly union PasswordlessConsumeOutcome(PasswordlessSignInConsumed, MailTokenInvalid, SystemStorageError);

public sealed partial class AuthStore
{
    public static readonly TimeSpan LoginCodeLifetime = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan MagicLinkLifetime = TimeSpan.FromMinutes(10);

    private const string LoginCodesCol = "login_codes";
    private const string MagicLinkTokensCol = "magic_link_tokens";
    private const string FailedAttemptsField = "failed_attempts";
    private const int MaxLoginCodeAttempts = 5;
    private const int MaxCodeAttemptCasRetries = 8;

    private readonly record struct CodeAttemptReserved(StoredDocument Document, long AttemptNumber);

    private readonly record struct CodeAttemptRejected;

    private readonly union CodeAttemptOutcome(CodeAttemptReserved, CodeAttemptRejected, SystemStorageError);

    private static readonly MailTokenInvalid InvalidLoginCode = new("This sign-in code is invalid, expired or was already used.");
    private static readonly MailTokenInvalid InvalidMagicLink = new("This sign-in link is invalid, expired or was already used.");

    public async ValueTask<LoginCodeIssueOutcome> IssueLoginCodeAsync(UserInfo user, CancellationToken cancellationToken)
    {
        var revoked = await RevokeUnusedMailTokensAsync(LoginCodesCol, user.Id, cancellationToken);
        if (revoked is SystemStorageError revokeFailure)
        {
            return revokeFailure;
        }

        var code = GenerateSixDigitCode();
        var now = timeProvider.GetUtcNow();
        var expiresAt = now.Add(LoginCodeLifetime);
        var payload = Payload(writer =>
        {
            writer.WriteString("code_hash", LoginCodeHash(user.Email, code));
            writer.WriteString("user_id", user.Id);
            writer.WriteString("email", user.Email);
            writer.WriteString("expires_at", FormatTimestamp(expiresAt));
            writer.WriteNumber(FailedAttemptsField, 0L);
            writer.WriteString("created_at", FormatTimestamp(now));
        });
        var inserted = await InsertAsync(LoginCodesCol, payload, cancellationToken);
        return inserted switch
        {
            StoredDocument => new IssuedLoginCode(code, expiresAt),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            SystemStorageError s => s,
        };
    }

    public async ValueTask<PasswordlessConsumeOutcome> ConsumeLoginCodeAsync(string? rawEmail, string? rawCode, CancellationToken cancellationToken)
    {
        if (AccountRules.NormalizeEmail(rawEmail) is not { } email || NormalizeSixDigitCode(rawCode) is not { } code)
        {
            return InvalidLoginCode;
        }

        var found = await FindLatestUnusedAsync(LoginCodesCol, Eq("email", email), cancellationToken);
        return found switch
        {
            StoredDocument doc => await VerifyAndConsumeLoginCodeAsync(doc, email, code, cancellationToken),
            NoMatchingDocument => InvalidLoginCode,
            SystemStorageError s => s,
        };
    }

    public ValueTask<MailTokenIssueOutcome> IssueMagicLinkTokenAsync(UserInfo user, CancellationToken cancellationToken) =>
        IssueMailTokenAsync(MagicLinkTokensCol, user, MagicLinkLifetime, revokePrevious: true, cancellationToken);

    public async ValueTask<PasswordlessConsumeOutcome> ConsumeMagicLinkAsync(string? token, CancellationToken cancellationToken)
    {
        if (!IsWellFormedMailToken(token))
        {
            return InvalidMagicLink;
        }

        var tokenHash = crypto.HashToken(token);
        if (!TryClaim(_mailTokensInFlight, tokenHash))
        {
            return InvalidMagicLink;
        }

        try
        {
            var found = await FindRedeemableAsync(MagicLinkTokensCol, tokenHash, cancellationToken);
            return found switch
            {
                StoredDocument doc => await CommitPasswordlessTokenAsync(MagicLinkTokensCol, doc, tokenHash, RedemptionKind.MagicLink, InvalidMagicLink, cancellationToken),
                MailTokenInvalid => InvalidMagicLink,
                SystemStorageError s => s,
            };
        }
        finally
        {
            Release(_mailTokensInFlight, tokenHash);
        }
    }

    private static CreateCollectionRequest[] PasswordlessCollections() =>
    [
        new(
            LoginCodesCol,
            CollectionMode.Schema,
            [
                new FieldDefinition("code_hash", FieldType.Text, Required: true, Unique: true),
                new FieldDefinition("user_id", FieldType.Ref, Required: true, RefCollection: UsersCol, OnDelete: OnDeleteAction.Cascade),
                new FieldDefinition("email", FieldType.Text, Required: true),
                new FieldDefinition("expires_at", FieldType.DateTime, Required: true),
                new FieldDefinition(UsedAtField, FieldType.DateTime),
                new FieldDefinition(FailedAttemptsField, FieldType.Whole, Required: true),
                new FieldDefinition("created_at", FieldType.DateTime, Required: true),
            ],
            [
                new IndexDefinition("login_codes_email", ["email"]),
            ]),
        MailTokenCollection(MagicLinkTokensCol),
    ];

    private async ValueTask<PasswordlessConsumeOutcome> VerifyAndConsumeLoginCodeAsync(
        StoredDocument doc,
        string email,
        string code,
        CancellationToken cancellationToken) =>
        await ReserveCodeAttemptAsync(LoginCodesCol, doc, MaxLoginCodeAttempts, cancellationToken) switch
        {
            CodeAttemptReserved reserved => await VerifyReservedLoginCodeAsync(reserved, email, code, cancellationToken),
            CodeAttemptRejected => InvalidLoginCode,
            SystemStorageError s => s,
        };

    private async ValueTask<PasswordlessConsumeOutcome> VerifyReservedLoginCodeAsync(
        CodeAttemptReserved reserved,
        string email,
        string code,
        CancellationToken cancellationToken)
    {
        var storedHash = GetString(reserved.Document, "code_hash");
        var expectedHash = LoginCodeHash(email, code);
        if (!FixedTimeEqualsHex(storedHash, expectedHash))
        {
            if (reserved.AttemptNumber >= MaxLoginCodeAttempts)
            {
                await MarkCodeExhaustedAsync(LoginCodesCol, reserved.Document, cancellationToken);
            }

            return InvalidLoginCode;
        }

        if (!TryClaim(_mailTokensInFlight, storedHash))
        {
            return InvalidLoginCode;
        }

        try
        {
            return await CommitPasswordlessTokenAsync(LoginCodesCol, reserved.Document, storedHash, RedemptionKind.EmailLoginCode, InvalidLoginCode, cancellationToken);
        }
        finally
        {
            Release(_mailTokensInFlight, storedHash);
        }
    }

    private async ValueTask<CodeAttemptOutcome> ReserveCodeAttemptAsync(
        string collection,
        StoredDocument initial,
        int maxAttempts,
        CancellationToken cancellationToken)
    {
        var current = initial;
        for (var retry = 0; retry < MaxCodeAttemptCasRetries; retry++)
        {
            if (retry > 0)
            {
                var reloaded = await engine.GetDocumentAsync(AuthDb, collection, initial.Id, cancellationToken: cancellationToken);
                switch (reloaded)
                {
                    case StoredDocument fresh:
                        current = fresh;
                        break;
                    case DocumentNotFound:
                    case EngineValidationFailure:
                        return new CodeAttemptRejected();
                    case CollectionNotFound nf:
                        return new SystemStorageError($"Collection '{nf.Name}' not found.");
                    case StorageFailure s:
                        return new SystemStorageError(s.Detail);
                }
            }

            var attempts = ReadCount(current, FailedAttemptsField);
            if (GetOptionalString(current, UsedAtField) is not null || IsExpired(current) || attempts >= maxAttempts)
            {
                return new CodeAttemptRejected();
            }

            var nextAttempts = attempts + 1;
            var updated = await engine.UpdateDocumentConditionalAsync(
                AuthDb,
                collection,
                current.Id,
                Payload(writer => writer.WriteNumber(FailedAttemptsField, nextAttempts)),
                partial: true,
                expectedUpdatedAt: FormatTimestamp(current.UpdatedAt),
                cancellationToken: cancellationToken);
            switch (updated)
            {
                case StoredDocument saved:
                    return new CodeAttemptReserved(saved, nextAttempts);
                case PreconditionFailed:
                    continue;
                case DocumentNotFound:
                    return new CodeAttemptRejected();
                case CollectionNotFound nf:
                    return new SystemStorageError($"Collection '{nf.Name}' not found.");
                case EngineValidationFailure v:
                    return new SystemStorageError(v.Message);
                case UniqueConstraintFailure u:
                    return new SystemStorageError(u.Detail);
                case ForeignKeyFailure fk:
                    return new SystemStorageError(fk.Detail);
                case StorageFailure s:
                    return new SystemStorageError(s.Detail);
            }
        }

        return new CodeAttemptRejected();
    }

    private async ValueTask MarkCodeExhaustedAsync(string collection, StoredDocument doc, CancellationToken cancellationToken)
    {
        _ = await engine.UpdateDocumentConditionalAsync(
            AuthDb,
            collection,
            doc.Id,
            Payload(writer => writer.WriteString(UsedAtField, FormatTimestamp(timeProvider.GetUtcNow()))),
            partial: true,
            expectedUpdatedAt: FormatTimestamp(doc.UpdatedAt),
            cancellationToken: cancellationToken);
    }

    private async ValueTask<PasswordlessConsumeOutcome> CommitPasswordlessTokenAsync(
        string collection,
        StoredDocument tokenDoc,
        string tokenHash,
        RedemptionKind kind,
        MailTokenInvalid invalid,
        CancellationToken cancellationToken)
    {
        var userId = GetString(tokenDoc, "user_id");
        var user = await engine.GetDocumentAsync(AuthDb, UsersCol, userId, cancellationToken: cancellationToken);
        if (user is not StoredDocument userDoc)
        {
            return user switch
            {
                DocumentNotFound => invalid,
                EngineValidationFailure => invalid,
                CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
                StorageFailure s => new SystemStorageError(s.Detail),
                _ => invalid,
            };
        }

        if (!string.Equals(GetString(userDoc, "email"), GetString(tokenDoc, "email"), StringComparison.OrdinalIgnoreCase))
        {
            return invalid;
        }

        var deleted = await ledger.IsUserDeletedAsync(userId, cancellationToken);
        if (deleted is not false)
        {
            return deleted switch
            {
                bool => invalid,
                SystemStorageError s => s,
            };
        }

        var wasUnverified = !GetOptionalBool(userDoc, "email_verified");
        var redemption = new Redemption(kind, tokenHash, userId, userId, null, ParseExpiry(tokenDoc));
        List<TransactionOperation> operations =
        [
            new TransactionOperation(
                TransactionOpKind.Update,
                collection,
                tokenDoc.Id,
                Payload(writer => writer.WriteString(UsedAtField, FormatTimestamp(timeProvider.GetUtcNow())))),
            new TransactionOperation(
                TransactionOpKind.Update,
                UsersCol,
                userId,
                Payload(writer => writer.WriteBoolean("email_verified", true))),
            ledger.Redeem(redemption),
        ];
        if (wasUnverified)
        {
            operations.Add(ledger.CutUserCredentials(userId, null, null));
        }

        var committed = await engine.ExecuteTransactionAsync(AuthDb, new TransactionRequest(operations), cancellationToken);
        var info = SystemStore.ToUserInfo(userDoc) with { EmailVerified = true };
        return committed switch
        {
            TransactionResponse => await ConfirmSinglePasswordlessUseAsync(tokenHash, info, wasUnverified, invalid, cancellationToken),
            DocumentNotFound => invalid,
            UniqueConstraintFailure u => await RejectReplayedPasswordlessAsync(redemption, u.Detail, invalid, cancellationToken),
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure st => new SystemStorageError(st.Detail),
        };
    }

    private async ValueTask<PasswordlessConsumeOutcome> ConfirmSinglePasswordlessUseAsync(
        string tokenHash,
        UserInfo user,
        bool wasUnverified,
        MailTokenInvalid invalid,
        CancellationToken cancellationToken)
    {
        var reuse = await ledger.ResolveReuseAsync(tokenHash, cancellationToken);
        return reuse switch
        {
            SingleRedemption => new PasswordlessSignInConsumed(user, wasUnverified),
            ReuseDetected => invalid,
            SystemStorageError s => s,
        };
    }

    private async ValueTask<PasswordlessConsumeOutcome> RejectReplayedPasswordlessAsync(
        Redemption redemption,
        string detail,
        MailTokenInvalid invalid,
        CancellationToken cancellationToken)
    {
        var replay = await ledger.ResolveReplayAsync([redemption], cancellationToken);
        return replay switch
        {
            NoReplay => new SystemStorageError(detail),
            ReuseDetected => invalid,
            SystemStorageError s => s,
        };
    }

    private async ValueTask<FindOneResult> FindLatestUnusedAsync(string collection, FilterNode ownerFilter, CancellationToken cancellationToken)
    {
        var filter = new FilterNode(
            FilterOperator.And,
            Children: [ownerFilter, new FilterNode(FilterOperator.IsNull, UsedAtField)]);
        var found = await FindManyAsync(
            collection,
            new QueryRequest(Where: filter, Sort: [new SortSpec("created_at", SortDirection.Desc)], Limit: 1, IncludeTotal: false),
            cancellationToken);
        return found switch
        {
            IReadOnlyList<StoredDocument> docs when docs.Count == 1 => docs[0],
            IReadOnlyList<StoredDocument> => new NoMatchingDocument(collection),
            SystemStorageError s => s,
        };
    }

    private string LoginCodeHash(string normalizedEmail, string code) =>
        crypto.HashToken($"login-code:{normalizedEmail}:{code}");

    private static string GenerateSixDigitCode() =>
        RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", CultureInfo.InvariantCulture);

    private static string? NormalizeSixDigitCode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        Span<char> digits = stackalloc char[6];
        var count = 0;
        foreach (var ch in raw)
        {
            if (char.IsWhiteSpace(ch) || ch == '-')
            {
                continue;
            }

            if (!char.IsAsciiDigit(ch) || count >= 6)
            {
                return null;
            }

            digits[count++] = ch;
        }

        return count == 6 ? new string(digits) : null;
    }

    private static long ReadCount(StoredDocument doc, string field) =>
        doc.Data.TryGetValue(field, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var value) ? value : 0L;

    private static bool FixedTimeEqualsHex(string left, string right) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(left), Encoding.ASCII.GetBytes(right));
}
