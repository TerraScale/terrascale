using System.Buffers;
using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth.Mfa;

public sealed partial class MfaStore(DocumentEngine engine, CryptoService crypto, AuthFailures failures, TimeProvider timeProvider) : IServerInitializer
{
    async ValueTask<StartupOutcome> IServerInitializer.InitializeServerAsync(CancellationToken cancellationToken) =>
        await InitializeAsync(cancellationToken) switch
        {
            AuthReady => new StartupReady(),
            AuthInitializeFailed failed => new StartupFailed(failed.Component, failed.Reason),
        };
    private const string SystemDb = SystemStore.SystemDb;
    private const string UsersCol = "users";
    private const string UserMfaCol = "user_mfa";
    private const string ChallengesCol = "mfa_challenges";
    private const string RecoveryHashContext = "terrascale:mfa-recovery:";
    private const int PageSize = 200;
    private const int MaxPages = 500;

    private readonly record struct NoMatch(string Collection);

    private readonly union FindOneResult(StoredDocument, NoMatch, SystemStorageError);

    private readonly union FindManyResult(IReadOnlyList<StoredDocument>, SystemStorageError);

    private readonly record struct CasLost(string Collection);

    private readonly union CasResult(StoredDocument, CasLost, SystemStorageError);

    public async ValueTask<AuthInitializeOutcome> InitializeAsync(CancellationToken cancellationToken)
    {
        CreateCollectionRequest[] collections =
        [
            new(
                UserMfaCol,
                CollectionMode.Schema,
                [
                    new FieldDefinition("user_id", FieldType.Ref, Required: true, Unique: true, RefCollection: UsersCol, OnDelete: OnDeleteAction.Cascade),
                    new FieldDefinition("secret_enc", FieldType.Text, Required: true),
                    new FieldDefinition("enabled", FieldType.Bool, Required: true),
                    new FieldDefinition("last_used_step", FieldType.Whole, Required: true),
                    new FieldDefinition("recovery_hashes_json", FieldType.Text, Required: true),
                    new FieldDefinition("enabled_at", FieldType.DateTime),
                    new FieldDefinition("updated_at", FieldType.DateTime, Required: true),
                    new FieldDefinition(FailedAttemptsField, FieldType.Whole),
                    new FieldDefinition(LockedUntilField, FieldType.DateTime),
                ]),
            new(
                ChallengesCol,
                CollectionMode.Schema,
                [
                    new FieldDefinition("token_hash", FieldType.Text, Required: true, Unique: true),
                    new FieldDefinition("user_id", FieldType.Ref, Required: true, RefCollection: UsersCol, OnDelete: OnDeleteAction.Cascade),
                    new FieldDefinition("expires_at", FieldType.DateTime, Required: true),
                    new FieldDefinition("used_at", FieldType.DateTime),
                    new FieldDefinition("failed_attempts", FieldType.Whole, Required: true),
                    new FieldDefinition("created_at", FieldType.DateTime, Required: true),
                ]),
        ];

        foreach (var request in collections)
        {
            var outcome = await engine.CreateCollectionAsync(SystemDb, request, cancellationToken);
            var failure = outcome switch
            {
                CollectionDefinition => null,
                CollectionAlreadyExists => null,
                EngineValidationFailure v => $"Collection '{request.Name}' schema is invalid: {v.Message}",
                StorageFailure s => $"Collection '{request.Name}' storage failed: {s.Detail}",
            };
            if (failure is not null)
            {
                return new AuthInitializeFailed(nameof(MfaStore), failure);
            }
        }

        foreach (var field in LockoutFields())
        {
            if (await EnsureFieldAsync(UserMfaCol, field, cancellationToken) is { } fieldFailure)
            {
                return new AuthInitializeFailed(nameof(MfaStore), fieldFailure);
            }
        }

        return new AuthReady(nameof(MfaStore));
    }

    private static FieldDefinition[] LockoutFields() =>
    [
        new(FailedAttemptsField, FieldType.Whole),
        new(LockedUntilField, FieldType.DateTime),
    ];

    private async ValueTask<string?> EnsureFieldAsync(string collection, FieldDefinition field, CancellationToken cancellationToken)
    {
        var existing = await engine.GetCollectionAsync(SystemDb, collection, cancellationToken);
        var present = existing switch
        {
            CollectionDefinition definition => definition.Fields.Any(candidate => candidate.Name == field.Name),
            CollectionNotFound => false,
            StorageFailure => false,
        };
        if (present)
        {
            return null;
        }

        var added = await engine.AddFieldAsync(SystemDb, collection, field, cancellationToken);
        return added switch
        {
            CollectionDefinition => null,
            CollectionNotFound nf => $"Collection '{nf.Name}' is missing.",
            EngineValidationFailure v => $"Field '{collection}.{field.Name}' is invalid: {v.Message}",
            UniqueConstraintFailure u => $"Field '{collection}.{field.Name}' is invalid: {u.Detail}",
            ForeignKeyFailure fk => $"Field '{collection}.{field.Name}' is invalid: {fk.Detail}",
            StorageFailure s => $"Field '{collection}.{field.Name}' storage failed: {s.Detail}",
        };
    }

    public async ValueTask<MfaEnabledOutcome> IsEnabledAsync(string userId, CancellationToken cancellationToken)
    {
        var found = await FindOneAsync(UserMfaCol, Eq("user_id", userId), cancellationToken);
        return found switch
        {
            StoredDocument doc => GetBool(doc, "enabled"),
            NoMatch => false,
            SystemStorageError s => s,
        };
    }

    public async ValueTask<MfaStatusOutcome> GetStatusAsync(string userId, CancellationToken cancellationToken)
    {
        var found = await FindOneAsync(UserMfaCol, Eq("user_id", userId), cancellationToken);
        return found switch
        {
            StoredDocument doc when GetBool(doc, "enabled") =>
                new MfaStatusResponse(true, RecoveryHashes(doc).Count, GetOptionalTimestamp(doc, "enabled_at")),
            StoredDocument => new MfaStatusResponse(false, 0, null),
            NoMatch => new MfaStatusResponse(false, 0, null),
            SystemStorageError s => s,
        };
    }

    public async ValueTask<MfaSetupOutcome> BeginSetupAsync(string userId, string email, CancellationToken cancellationToken)
    {
        var found = await FindOneAsync(UserMfaCol, Eq("user_id", userId), cancellationToken);
        return found switch
        {
            StoredDocument doc when GetBool(doc, "enabled") => new MfaAlreadyEnabled(userId),
            StoredDocument doc => await WritePendingAsync(userId, email, doc, cancellationToken),
            NoMatch => await WritePendingAsync(userId, email, null, cancellationToken),
            SystemStorageError s => s,
        };
    }

    public async ValueTask<MfaConfirmOutcome> ConfirmAsync(string userId, string? code, CancellationToken cancellationToken)
    {
        if (code?.Trim() is not { } trimmed || !TotpCodec.IsTotpShape(trimmed))
        {
            return new MfaCodeRejected("Enter the 6-digit code from your authenticator app.");
        }

        var found = await FindOneAsync(UserMfaCol, Eq("user_id", userId), cancellationToken);
        return found switch
        {
            StoredDocument doc when GetBool(doc, "enabled") => new MfaAlreadyEnabled(userId),
            StoredDocument doc => await ConfirmPendingAsync(doc, trimmed, cancellationToken),
            NoMatch => new MfaNotPending(userId),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<MfaSetupOutcome> WritePendingAsync(string userId, string email, StoredDocument? existing, CancellationToken cancellationToken)
    {
        var secret = TotpCodec.GenerateSecret();
        var base32 = TotpCodec.Base32Encode(secret);
        var codes = TotpCodec.GenerateRecoveryCodes();
        var hashes = codes.Select(HashRecoveryCode).ToArray();
        var now = FormatTimestamp(timeProvider.GetUtcNow());
        var payload = Payload(writer =>
        {
            writer.WriteString("user_id", userId);
            writer.WriteString("secret_enc", crypto.EncryptSecret(base32));
            writer.WriteBoolean("enabled", false);
            writer.WriteNumber("last_used_step", 0L);
            writer.WriteString("recovery_hashes_json", JsonSerializer.Serialize(hashes, ServerJson.Options));
            writer.WriteString("updated_at", now);
        });
        var written = existing is { } doc
            ? await ReplaceAsync(doc.Id, payload, cancellationToken)
            : await InsertAsync(UserMfaCol, payload, cancellationToken);
        return written switch
        {
            StoredDocument => new MfaSetupResponse(base32, TotpCodec.BuildOtpauthUri(email, base32), codes),
            CasLost => new MfaConflict("MFA setup changed concurrently. Try again."),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<MfaConfirmOutcome> ConfirmPendingAsync(StoredDocument doc, string code, CancellationToken cancellationToken)
    {
        if (DecryptSecret(doc) is not { } secret)
        {
            return new SystemStorageError("Stored MFA secret could not be decrypted.");
        }

        var now = timeProvider.GetUtcNow();
        if (TotpCodec.MatchStep(secret, code, TotpCodec.TimeStep(now), GetLong(doc, "last_used_step")) is not { } step)
        {
            return new MfaCodeRejected("The authenticator code is invalid or expired.");
        }

        var reset = await failures.ResetAsync(GetString(doc, "user_id"), FailureScope.Mfa, cancellationToken);
        switch (reset)
        {
            case FailureTurnBusy busy:
                return new MfaBusy(busy.RetryAfter);
            case SystemStorageError failure:
                return failure;
        }

        var stamp = FormatTimestamp(now);
        var updated = await CompareAndSetAsync(UserMfaCol, doc, Payload(writer =>
        {
            writer.WriteBoolean("enabled", true);
            writer.WriteNumber("last_used_step", step);
            writer.WriteString("enabled_at", stamp);
            writer.WriteString("updated_at", stamp);
        }), cancellationToken);
        return updated switch
        {
            StoredDocument saved => new MfaConfirmResponse(true, RecoveryHashes(saved).Count),
            CasLost => new MfaCodeRejected("MFA setup changed concurrently. Try again."),
            SystemStorageError s => s,
        };
    }

    private string HashRecoveryCode(string normalized) => crypto.HashToken(RecoveryHashContext + normalized);

    private byte[]? DecryptSecret(StoredDocument doc) =>
        crypto.DecryptSecret(GetString(doc, "secret_enc")) switch
        {
            string base32 => TotpCodec.TryBase32Decode(base32, out var bytes) ? bytes : null,
            SecretDecryptFailed => null,
        };

    private static List<string> RecoveryHashes(StoredDocument doc) =>
        JsonSerializer.Deserialize<List<string>>(GetString(doc, "recovery_hashes_json"), ServerJson.Options) ?? [];

    private async ValueTask<FindOneResult> FindOneAsync(string collection, FilterNode filter, CancellationToken cancellationToken)
    {
        var found = await engine.QueryAsync(SystemDb, collection, new QueryRequest(Where: filter, Limit: 1), cancellationToken);
        return found switch
        {
            QueryResponse r when r.Items.Count == 1 => r.Items[0],
            QueryResponse => new NoMatch(collection),
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<FindManyResult> FindManyAsync(string collection, FilterNode filter, CancellationToken cancellationToken)
    {
        var found = await engine.QueryAsync(SystemDb, collection, new QueryRequest(Where: filter, Limit: PageSize), cancellationToken);
        return found switch
        {
            QueryResponse r => r.Items,
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<CasResult> InsertAsync(string collection, JsonElement payload, CancellationToken cancellationToken)
    {
        var inserted = await engine.InsertDocumentAsync(SystemDb, collection, payload, cancellationToken: cancellationToken);
        return inserted switch
        {
            StoredDocument doc => doc,
            UniqueConstraintFailure => new CasLost(collection),
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            DocumentNotFound dnf => new SystemStorageError($"Document '{dnf.Id}' not found in '{dnf.Collection}'."),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<CasResult> ReplaceAsync(string id, JsonElement payload, CancellationToken cancellationToken)
    {
        var updated = await engine.UpdateDocumentAsync(SystemDb, UserMfaCol, id, payload, partial: false, cancellationToken: cancellationToken);
        return updated switch
        {
            StoredDocument doc => doc,
            DocumentNotFound => new CasLost(UserMfaCol),
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private ValueTask<CasResult> CompareAndSetAsync(string collection, StoredDocument doc, JsonElement patch, CancellationToken cancellationToken) =>
        CompareAndSetAsync(collection, doc.Id, doc.UpdatedAt, patch, cancellationToken);

    private async ValueTask<CasResult> CompareAndSetAsync(
        string collection,
        string id,
        DateTimeOffset expectedUpdatedAt,
        JsonElement patch,
        CancellationToken cancellationToken)
    {
        var updated = await engine.UpdateDocumentConditionalAsync(
            SystemDb,
            collection,
            id,
            patch,
            partial: true,
            expectedUpdatedAt.ToString("O", CultureInfo.InvariantCulture),
            cancellationToken);
        return updated switch
        {
            StoredDocument saved => saved,
            PreconditionFailed => new CasLost(collection),
            DocumentNotFound => new CasLost(collection),
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<SystemStorageError?> RemoveAsync(string collection, string id, CancellationToken cancellationToken)
    {
        var removed = await engine.DeleteDocumentAsync(SystemDb, collection, id, cancellationToken);
        return removed switch
        {
            DocumentDeleted => null,
            DocumentNotFound => null,
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private static FilterNode Eq(string field, string value) =>
        new(FilterOperator.Eq, field, JsonSerializer.SerializeToElement(value, ServerJson.Options));

    private static string FormatTimestamp(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static string GetString(StoredDocument doc, string field) =>
        doc.Data.TryGetValue(field, out var el) && el.ValueKind == JsonValueKind.String && el.GetString() is { } text ? text : string.Empty;

    private static bool GetBool(StoredDocument doc, string field) =>
        doc.Data.TryGetValue(field, out var el) && el.ValueKind == JsonValueKind.True;

    private static long GetLong(StoredDocument doc, string field) =>
        doc.Data.TryGetValue(field, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var value) ? value : 0L;

    private static DateTimeOffset? GetOptionalTimestamp(StoredDocument doc, string field) =>
        doc.Data.TryGetValue(field, out var el)
        && el.ValueKind == JsonValueKind.String
        && DateTimeOffset.TryParse(el.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var value)
            ? value
            : null;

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
