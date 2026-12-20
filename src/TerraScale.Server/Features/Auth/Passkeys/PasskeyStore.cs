using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth.Passkeys;

public sealed class PasskeyStore(
    DocumentEngine engine,
    CryptoService crypto,
    AuthStore authStore,
    AuthLedger ledger,
    ServerConfig config,
    TimeProvider timeProvider) : IServerInitializer, IDisposable
{
    public static readonly TimeSpan ChallengeLifetime = TimeSpan.FromMinutes(5);
    public const int MaxNameLength = 80;
    public const int MaxPasskeysPerUser = 32;

    private static string AuthDb => PlatformStorage.AuthDb;
    private const string UsersCol = "users";
    private const string PasskeysCol = "passkeys";
    private const string ChallengesCol = "passkey_challenges";
    private const string EngineTimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffffffZ";
    private const int ChallengeTimeoutMs = 300_000;

    private readonly KeyedGatePool _registrations = new();
    private readonly HashSet<string> _challengesInFlight = new(StringComparer.Ordinal);

    public void Dispose() => _registrations.Dispose();

    async ValueTask<StartupOutcome> IServerInitializer.InitializeServerAsync(CancellationToken cancellationToken)
    {
        CreateCollectionRequest[] collections =
        [
            new(
                PasskeysCol,
                CollectionMode.Schema,
                [
                    new FieldDefinition("user_id", FieldType.Ref, Required: true, RefCollection: UsersCol, OnDelete: OnDeleteAction.Cascade),
                    new FieldDefinition("credential_id", FieldType.Text, Required: true, Unique: true),
                    new FieldDefinition("name", FieldType.Text, Required: true),
                    new FieldDefinition("algorithm", FieldType.Whole, Required: true),
                    new FieldDefinition("public_key", FieldType.Text, Required: true),
                    new FieldDefinition("sign_count", FieldType.Whole, Required: true),
                    new FieldDefinition("transports_json", FieldType.Text),
                    new FieldDefinition("created_at", FieldType.DateTime, Required: true),
                    new FieldDefinition("last_used_at", FieldType.DateTime),
                ],
                [
                    new IndexDefinition("passkeys_user", ["user_id"]),
                ]),
            new(
                ChallengesCol,
                CollectionMode.Schema,
                [
                    new FieldDefinition("challenge_hash", FieldType.Text, Required: true, Unique: true),
                    new FieldDefinition("challenge", FieldType.Text, Required: true),
                    new FieldDefinition("kind", FieldType.Text, Required: true),
                    new FieldDefinition("user_id", FieldType.Text),
                    new FieldDefinition("expires_at", FieldType.DateTime, Required: true),
                    new FieldDefinition("used_at", FieldType.DateTime),
                    new FieldDefinition("created_at", FieldType.DateTime, Required: true),
                ]),
        ];

        foreach (var request in collections)
        {
            var outcome = await engine.CreateCollectionAsync(AuthDb, request, cancellationToken);
            var failure = outcome switch
            {
                CollectionDefinition => null,
                CollectionAlreadyExists => null,
                EngineValidationFailure v => $"Collection '{request.Name}' schema is invalid: {v.Message}",
                StorageFailure s => $"Collection '{request.Name}' storage failed: {s.Detail}",
            };
            if (failure is not null)
            {
                return new StartupFailed(nameof(PasskeyStore), failure);
            }
        }

        return new StartupReady();
    }

    public async ValueTask<PasskeyListOutcome> ListAsync(string userId, CancellationToken cancellationToken)
    {
        var found = await QueryManyAsync(
            PasskeysCol,
            new QueryRequest(
                Where: Eq("user_id", userId),
                Sort: [new SortSpec("created_at", SortDirection.Desc)],
                Select: ["name", "created_at", "last_used_at"],
                Limit: MaxPasskeysPerUser,
                IncludeTotal: false),
            cancellationToken);
        return found switch
        {
            IReadOnlyList<StoredDocument> docs => (IReadOnlyList<PasskeyInfo>)docs.Select(ToInfo).ToArray(),
            SystemStorageError s => s,
        };
    }

    private ValueTask<QueryManyOutcome> ListDescriptorsAsync(string userId, CancellationToken cancellationToken) =>
        QueryManyAsync(
            PasskeysCol,
            new QueryRequest(Where: Eq("user_id", userId), Select: ["credential_id", "transports_json"], Limit: MaxPasskeysPerUser, IncludeTotal: false),
            cancellationToken);

    private static string RegisterStepUpKind(string? sessionId) =>
        "register_stepup:" + (sessionId ?? string.Empty);

    public async ValueTask<PasskeyRegisterOptionsOutcome> CreateRegisterOptionsAsync(UserInfo user, string? sessionId, CancellationToken cancellationToken)
    {
        var existing = await ListDescriptorsAsync(user.Id, cancellationToken);
        return existing switch
        {
            IReadOnlyList<StoredDocument> docs when docs.Count >= MaxPasskeysPerUser => RegistrationLimitReached(),
            IReadOnlyList<StoredDocument> docs => await IssueRegisterOptionsAsync(user, sessionId, docs, cancellationToken),
            SystemStorageError failure => failure,
        };
    }

    public async ValueTask<PasskeyChallengeCheckOutcome> HasStepUpRegistrationChallengeAsync(
        string userId,
        string? sessionId,
        string? challengeId,
        CancellationToken cancellationToken) =>
        await LoadChallengeAsync(challengeId, RegisterStepUpKind(sessionId), userId, cancellationToken) switch
        {
            StoredDocument => true,
            PasskeyInvalid => false,
            SystemStorageError failure => failure,
        };

    private static SystemConflict RegistrationLimitReached() =>
        new($"You can register at most {MaxPasskeysPerUser} passkeys per account. Remove a passkey before adding another.");

    private async ValueTask<PasskeyRegisterOptionsOutcome> IssueRegisterOptionsAsync(
        UserInfo user,
        string? sessionId,
        IReadOnlyList<StoredDocument> docs,
        CancellationToken cancellationToken)
    {
        var exclude = docs.Select(ToDescriptor).ToArray();
        var issued = await InsertChallengeAsync(RegisterStepUpKind(sessionId), user.Id, cancellationToken);
        return issued switch
        {
            IssuedChallenge challenge => new PasskeyRegisterOptionsResponse(
                challenge.ChallengeId,
                challenge.Challenge,
                new PasskeyRpInfo(WebAuthnVerifier.ResolveRpId(config), "TerraScale"),
                new PasskeyUserEntity(CryptoService.Base64UrlEncode(Encoding.UTF8.GetBytes(user.Id)), user.Email, user.Name is { Length: > 0 } name ? name : user.Email),
                [new PasskeyCredParam("public-key", WebAuthnVerifier.AlgEs256), new PasskeyCredParam("public-key", WebAuthnVerifier.AlgRs256)],
                exclude,
                ChallengeTimeoutMs,
                "none"),
            SystemStorageError s => s,
        };
    }

    public async ValueTask<PasskeyRegisterOutcome> CompleteRegisterAsync(
        string userId,
        string? sessionId,
        PasskeyRegisterVerifyRequest request,
        bool allowLegacyRegister,
        CancellationToken cancellationToken)
    {
        await using var registration = await _registrations.AcquireAsync(userId, cancellationToken);
        var existing = await QueryManyAsync(PasskeysCol, new QueryRequest(Where: Eq("user_id", userId), Select: ["id"], Limit: MaxPasskeysPerUser, IncludeTotal: false), cancellationToken);
        if (existing is SystemStorageError countFailure)
        {
            return countFailure;
        }

        if (existing is IReadOnlyList<StoredDocument> existingDocs && existingDocs.Count >= MaxPasskeysPerUser)
        {
            return RegistrationLimitReached();
        }

        var challenge = await LoadChallengeAsync(request.ChallengeId, RegisterStepUpKind(sessionId), userId, cancellationToken);
        if (challenge is PasskeyInvalid && allowLegacyRegister)
        {
            challenge = await LoadChallengeAsync(request.ChallengeId, "register", userId, cancellationToken);
        }

        if (challenge is not StoredDocument challengeDoc)
        {
            return challenge switch
            {
                PasskeyInvalid invalid => invalid,
                SystemStorageError s => s,
                _ => new PasskeyInvalid("This passkey registration challenge is invalid or expired."),
            };
        }

        var challengeHash = GetString(challengeDoc, "challenge_hash");
        if (!TryClaim(challengeHash))
        {
            return new PasskeyInvalid("This passkey registration challenge was already used.");
        }

        try
        {
            var verified = WebAuthnVerifier.VerifyAttestation(
                GetString(challengeDoc, "challenge"),
                WebAuthnVerifier.ResolveRpId(config),
                WebAuthnVerifier.ResolveOrigin(config),
                request.CredentialId,
                request.ClientDataJson,
                request.AttestationObject);
            if (verified is not VerifiedAttestation attestation)
            {
                return verified is PasskeyInvalid invalid ? invalid : new PasskeyInvalid("The passkey attestation could not be verified.");
            }
            var now = timeProvider.GetUtcNow();
            var label = NormalizeName(request.Name) ?? "Passkey";
            var passkeyId = Ulid.NewUlid().ToString().ToLowerInvariant();
            var transports = request.Transports is { Count: > 0 } list
                ? JsonSerializer.Serialize(list.Where(static t => t.Length is > 0 and <= 32).Take(6).ToArray(), ServerJson.Options)
                : null;
            var redemption = new Redemption(
                RedemptionKind.PasskeyChallenge,
                challengeHash,
                userId,
                passkeyId,
                null,
                ParseTimestamp(challengeDoc, "expires_at") ?? now.Add(ChallengeLifetime));
            TransactionOperation[] operations =
            [
                new(
                    TransactionOpKind.Update,
                    ChallengesCol,
                    challengeDoc.Id,
                    Payload(writer => writer.WriteString("used_at", FormatTimestamp(now)))),
                new(
                    TransactionOpKind.Create,
                    PasskeysCol,
                    passkeyId,
                    Payload(writer =>
                    {
                        writer.WriteString("user_id", userId);
                        writer.WriteString("credential_id", attestation.CredentialId);
                        writer.WriteString("name", label);
                        writer.WriteNumber("algorithm", attestation.Algorithm);
                        writer.WriteString("public_key", attestation.PublicKeySpki);
                        writer.WriteNumber("sign_count", attestation.SignCount);
                        if (transports is not null)
                        {
                            writer.WriteString("transports_json", transports);
                        }

                        writer.WriteString("created_at", FormatTimestamp(now));
                    })),
                ledger.Redeem(redemption),
            ];

            var committed = await engine.ExecuteTransactionAsync(AuthDb, new TransactionRequest(operations), cancellationToken);
            return committed switch
            {
                TransactionResponse => new PasskeyInfo(passkeyId, label, now, null),
                UniqueConstraintFailure => new SystemConflict("That passkey is already registered."),
                DocumentNotFound => new PasskeyInvalid("This passkey registration challenge is invalid or expired."),
                CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
                EngineValidationFailure v => new SystemStorageError(v.Message),
                ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
                StorageFailure st => new SystemStorageError(st.Detail),
            };
        }
        finally
        {
            Release(challengeHash);
        }
    }

    public async ValueTask<PasskeyLoginOptionsOutcome> CreateLoginOptionsAsync(CancellationToken cancellationToken)
    {
        var issued = await InsertChallengeAsync("login", userId: null, cancellationToken);
        return issued switch
        {
            IssuedChallenge challenge => new PasskeyLoginOptionsResponse(
                challenge.ChallengeId,
                challenge.Challenge,
                WebAuthnVerifier.ResolveRpId(config),
                ChallengeTimeoutMs,
                "preferred",
                []),
            SystemStorageError s => s,
        };
    }

    public async ValueTask<PasskeyLoginOutcome> CompleteLoginAsync(PasskeyLoginVerifyRequest request, CancellationToken cancellationToken)
    {
        var challenge = await LoadChallengeAsync(request.ChallengeId, "login", expectedUserId: null, cancellationToken);
        if (challenge is not StoredDocument challengeDoc)
        {
            return challenge switch
            {
                PasskeyInvalid invalid => invalid,
                SystemStorageError s => s,
                _ => new PasskeyInvalid("This passkey sign-in challenge is invalid or expired."),
            };
        }

        var challengeHash = GetString(challengeDoc, "challenge_hash");
        if (!TryClaim(challengeHash))
        {
            return new PasskeyInvalid("This passkey sign-in challenge was already used.");
        }

        try
        {
            var credFound = await QueryOneAsync(PasskeysCol, Eq("credential_id", request.CredentialId), cancellationToken);
            if (credFound is not StoredDocument credDoc)
            {
                return credFound switch
                {
                    SystemStorageError s => s,
                    _ => new PasskeyInvalid("No matching passkey was found for this account."),
                };
            }

            var userId = GetString(credDoc, "user_id");
            var expectedChallengeUserId = GetOptionalString(challengeDoc, "user_id");
            if (expectedChallengeUserId is { Length: > 0 } && !string.Equals(expectedChallengeUserId, userId, StringComparison.Ordinal))
            {
                return new PasskeyInvalid("This passkey does not match the requested account.");
            }

            var verified = WebAuthnVerifier.VerifyAssertion(
                GetString(challengeDoc, "challenge"),
                WebAuthnVerifier.ResolveRpId(config),
                WebAuthnVerifier.ResolveOrigin(config),
                (int)GetLong(credDoc, "algorithm"),
                GetString(credDoc, "public_key"),
                GetLong(credDoc, "sign_count"),
                request.ClientDataJson,
                request.AuthenticatorData,
                request.Signature);
            if (verified is not VerifiedAssertion assertion)
            {
                return verified is PasskeyInvalid invalid ? invalid : new PasskeyInvalid("The passkey assertion could not be verified.");
            }
            var userLookup = await authStore.GetUserByIdAsync(userId, cancellationToken);
            if (userLookup is not UserInfo user)
            {
                return userLookup switch
                {
                    SystemStorageError s => s,
                    _ => new PasskeyInvalid("The account for this passkey no longer exists."),
                };
            }

            var now = timeProvider.GetUtcNow();
            var redemption = new Redemption(
                RedemptionKind.PasskeyChallenge,
                challengeHash,
                userId,
                userId,
                null,
                ParseTimestamp(challengeDoc, "expires_at") ?? now.Add(ChallengeLifetime));
            TransactionOperation[] operations =
            [
                new(
                    TransactionOpKind.Update,
                    ChallengesCol,
                    challengeDoc.Id,
                    Payload(writer => writer.WriteString("used_at", FormatTimestamp(now)))),
                new(
                    TransactionOpKind.Update,
                    PasskeysCol,
                    credDoc.Id,
                    Payload(writer =>
                    {
                        writer.WriteNumber("sign_count", assertion.SignCount);
                        writer.WriteString("last_used_at", FormatTimestamp(now));
                    })),
                ledger.Redeem(redemption),
            ];

            var committed = await engine.ExecuteTransactionAsync(AuthDb, new TransactionRequest(operations), cancellationToken);
            return committed switch
            {
                TransactionResponse => await ConfirmSingleLoginUseAsync(challengeHash, user, assertion.UserVerified, cancellationToken),
                DocumentNotFound => new PasskeyInvalid("This passkey sign-in challenge is invalid or expired."),
                UniqueConstraintFailure u => await RejectReplayAsync(redemption, u.Detail, cancellationToken),
                CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
                EngineValidationFailure v => new SystemStorageError(v.Message),
                ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
                StorageFailure st => new SystemStorageError(st.Detail),
            };
        }
        finally
        {
            Release(challengeHash);
        }
    }

    public async ValueTask<PasskeyRenameOutcome> RenameAsync(string userId, string passkeyId, string? rawName, CancellationToken cancellationToken)
    {
        if (NormalizeName(rawName) is not { } name)
        {
            return new SystemValidation($"Passkey names use 1 to {MaxNameLength} characters.");
        }

        var existing = await engine.GetDocumentAsync(AuthDb, PasskeysCol, passkeyId, cancellationToken: cancellationToken);
        if (existing is not StoredDocument doc || !string.Equals(GetString(doc, "user_id"), userId, StringComparison.Ordinal))
        {
            return existing switch
            {
                CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
                StorageFailure s => new SystemStorageError(s.Detail),
                _ => new PasskeyNotFound(passkeyId),
            };
        }

        var updated = await engine.UpdateDocumentAsync(
            AuthDb,
            PasskeysCol,
            passkeyId,
            Payload(writer => writer.WriteString("name", name)),
            partial: true,
            cancellationToken: cancellationToken);
        return updated switch
        {
            StoredDocument saved => ToInfo(saved),
            DocumentNotFound => new PasskeyNotFound(passkeyId),
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            EngineValidationFailure v => new SystemValidation(v.Message),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<PasskeyDeleteOutcome> DeleteAsync(string userId, string passkeyId, CancellationToken cancellationToken)
    {
        var existing = await engine.GetDocumentAsync(AuthDb, PasskeysCol, passkeyId, cancellationToken: cancellationToken);
        if (existing is not StoredDocument doc || !string.Equals(GetString(doc, "user_id"), userId, StringComparison.Ordinal))
        {
            return existing switch
            {
                CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
                StorageFailure s => new SystemStorageError(s.Detail),
                _ => new PasskeyNotFound(passkeyId),
            };
        }

        var deleted = await engine.DeleteDocumentAsync(AuthDb, PasskeysCol, passkeyId, cancellationToken);
        return deleted switch
        {
            DocumentDeleted => true,
            DocumentNotFound => new PasskeyNotFound(passkeyId),
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<int> PruneExpiredChallengesAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var filter = new FilterNode(
            FilterOperator.Or,
            Children:
            [
                new FilterNode(
                    FilterOperator.Lt,
                    "expires_at",
                    JsonSerializer.SerializeToElement(now.UtcDateTime.ToString(EngineTimestampFormat, CultureInfo.InvariantCulture), ServerJson.Options)),
                new FilterNode(FilterOperator.IsNull, "used_at", JsonSerializer.SerializeToElement(false, ServerJson.Options)),
            ]);
        var purged = 0;
        for (var page = 0; page < 100; page++)
        {
            var found = await QueryManyAsync(ChallengesCol, new QueryRequest(Where: filter, Select: ["id"], Limit: 200, IncludeTotal: false), cancellationToken);
            if (found is not IReadOnlyList<StoredDocument> docs || docs.Count == 0)
            {
                return purged;
            }

            foreach (var doc in docs)
            {
                if (await engine.DeleteDocumentAsync(AuthDb, ChallengesCol, doc.Id, cancellationToken) is DocumentDeleted)
                {
                    purged++;
                }
            }

            if (docs.Count < 200)
            {
                return purged;
            }
        }

        return purged;
    }

    private readonly record struct IssuedChallenge(string ChallengeId, string Challenge);

    private readonly union IssueChallengeOutcome(IssuedChallenge, SystemStorageError);

    private readonly union ChallengeLookupOutcome(StoredDocument, PasskeyInvalid, SystemStorageError);

    private readonly record struct NoMatch;

    private readonly union QueryOneOutcome(StoredDocument, NoMatch, SystemStorageError);

    private readonly union QueryManyOutcome(IReadOnlyList<StoredDocument>, SystemStorageError);

    private async ValueTask<IssueChallengeOutcome> InsertChallengeAsync(string kind, string? userId, CancellationToken cancellationToken)
    {
        var challengeId = crypto.GenerateUrlSafeToken(32);
        var challenge = crypto.GenerateUrlSafeToken(32);
        var now = timeProvider.GetUtcNow();
        var expiresAt = now.Add(ChallengeLifetime);
        var payload = Payload(writer =>
        {
            writer.WriteString("challenge_hash", crypto.HashToken(challengeId));
            writer.WriteString("challenge", challenge);
            writer.WriteString("kind", kind);
            if (userId is not null)
            {
                writer.WriteString("user_id", userId);
            }

            writer.WriteString("expires_at", FormatTimestamp(expiresAt));
            writer.WriteString("created_at", FormatTimestamp(now));
        });
        var inserted = await engine.InsertDocumentAsync(AuthDb, ChallengesCol, payload, cancellationToken: cancellationToken);
        return inserted switch
        {
            StoredDocument => new IssuedChallenge(challengeId, challenge),
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            DocumentNotFound dnf => new SystemStorageError(dnf.Id),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<ChallengeLookupOutcome> LoadChallengeAsync(
        string? challengeId,
        string expectedKind,
        string? expectedUserId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(challengeId) || challengeId.Length > 128)
        {
            return new PasskeyInvalid("The passkey challenge is missing or invalid.");
        }

        var found = await QueryOneAsync(ChallengesCol, Eq("challenge_hash", crypto.HashToken(challengeId)), cancellationToken);
        if (found is not StoredDocument doc)
        {
            return found switch
            {
                SystemStorageError s => s,
                _ => new PasskeyInvalid("This passkey challenge is invalid, expired or was already used."),
            };
        }

        var expiresAt = ParseTimestamp(doc, "expires_at");
        if (GetOptionalString(doc, "used_at") is not null
            || expiresAt is null
            || expiresAt <= timeProvider.GetUtcNow()
            || !string.Equals(GetString(doc, "kind"), expectedKind, StringComparison.Ordinal))
        {
            return new PasskeyInvalid("This passkey challenge is invalid, expired or was already used.");
        }

        if (expectedUserId is not null && !string.Equals(GetOptionalString(doc, "user_id"), expectedUserId, StringComparison.Ordinal))
        {
            return new PasskeyInvalid("This passkey challenge does not belong to your account.");
        }

        return doc;
    }

    private async ValueTask<PasskeyLoginOutcome> ConfirmSingleLoginUseAsync(
        string challengeHash,
        UserInfo user,
        bool userVerified,
        CancellationToken cancellationToken)
    {
        var reuse = await ledger.ResolveReuseAsync(challengeHash, cancellationToken);
        return reuse switch
        {
            SingleRedemption => new PasskeyLoginVerified(user, userVerified),
            ReuseDetected => new PasskeyInvalid("This passkey challenge was already used."),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<PasskeyLoginOutcome> RejectReplayAsync(Redemption redemption, string detail, CancellationToken cancellationToken)
    {
        var replay = await ledger.ResolveReplayAsync([redemption], cancellationToken);
        return replay switch
        {
            NoReplay => new SystemStorageError(detail),
            ReuseDetected => new PasskeyInvalid("This passkey challenge was already used."),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<QueryOneOutcome> QueryOneAsync(string collection, FilterNode filter, CancellationToken cancellationToken)
    {
        var found = await engine.QueryAsync(AuthDb, collection, new QueryRequest(Where: filter, Limit: 1, IncludeTotal: false), cancellationToken);
        return found switch
        {
            QueryResponse r when r.Items.Count == 1 => r.Items[0],
            QueryResponse => new NoMatch(),
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<QueryManyOutcome> QueryManyAsync(string collection, QueryRequest request, CancellationToken cancellationToken)
    {
        var found = await engine.QueryAsync(AuthDb, collection, request, cancellationToken);
        return found switch
        {
            QueryResponse r => (IReadOnlyList<StoredDocument>)r.Items,
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private bool TryClaim(string key)
    {
        lock (_challengesInFlight)
        {
            return _challengesInFlight.Add(key);
        }
    }

    private void Release(string key)
    {
        lock (_challengesInFlight)
        {
            _challengesInFlight.Remove(key);
        }
    }

    private static PasskeyInfo ToInfo(StoredDocument doc) =>
        new(doc.Id, GetString(doc, "name"), ParseTimestamp(doc, "created_at") ?? doc.CreatedAt, ParseTimestamp(doc, "last_used_at"));

    private static PasskeyDescriptor ToDescriptor(StoredDocument doc)
    {
        IReadOnlyList<string>? transports = null;
        if (GetOptionalString(doc, "transports_json") is { Length: > 0 } raw)
        {
            transports = JsonSerializer.Deserialize<string[]>(raw, ServerJson.Options);
        }

        return new PasskeyDescriptor(GetString(doc, "credential_id"), "public-key", transports);
    }

    private static string? NormalizeName(string? raw)
    {
        var trimmed = raw?.Trim();
        return trimmed is { Length: > 0 and <= MaxNameLength } ? trimmed : null;
    }

    private static FilterNode Eq(string field, string value) =>
        new(FilterOperator.Eq, field, JsonSerializer.SerializeToElement(value, ServerJson.Options));

    private static string FormatTimestamp(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset? ParseTimestamp(StoredDocument doc, string field) =>
        GetOptionalString(doc, field) is { } text
        && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : null;

    private static string GetString(StoredDocument doc, string field) =>
        doc.Data.TryGetValue(field, out var el) && el.ValueKind == JsonValueKind.String && el.GetString() is { } text ? text : string.Empty;

    private static string? GetOptionalString(StoredDocument doc, string field) =>
        doc.Data.TryGetValue(field, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static long GetLong(StoredDocument doc, string field) =>
        doc.Data.TryGetValue(field, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var value) ? value : 0L;

    private static JsonElement Payload(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            write(writer);
            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }
}
