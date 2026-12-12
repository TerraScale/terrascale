using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public readonly record struct AuthReady(string Component);

public readonly record struct AuthInitializeFailed(string Component, string Reason);

public readonly union AuthInitializeOutcome(AuthReady, AuthInitializeFailed);

public readonly record struct UserNotFound(string UserId);

public readonly union AuthUserLookupOutcome(UserInfo, UserNotFound, SystemStorageError);

public readonly record struct StoredSigningKey(string Kid, string Algorithm, string EncryptedPrivatePem, DateTimeOffset CreatedAt);

public readonly union SigningKeyListOutcome(IReadOnlyList<StoredSigningKey>, SystemStorageError);

public readonly union SigningKeySaveOutcome(StoredSigningKey, SystemStorageError);

public readonly record struct IssuedSocialState(string State, string CodeChallenge);

public readonly union SocialStateCreateOutcome(IssuedSocialState, SystemStorageError);

public readonly record struct SocialStateGrant(string Provider, string CodeVerifier, string? ReturnUrl, string StateKey, DateTimeOffset ExpiresAt, string? ExpectedUserId);

public readonly record struct SocialStateInvalid(string Reason);

public readonly union SocialStateConsumeOutcome(SocialStateGrant, SocialStateInvalid, SystemStorageError);

public readonly record struct SocialEmailUnverified(string Provider);

public readonly record struct SocialEmailConflict(string Provider, string Email);

public readonly union SocialResolveOutcome(UserInfo, PlatformFeatureDisabled, SocialEmailUnverified, SocialEmailConflict, SystemConflict, SystemValidation, SystemStorageError);

public readonly union SocialIdentityListOutcome(IReadOnlyList<SocialIdentityInfo>, SystemStorageError);

public readonly record struct SocialIdentityNotLinked(string Provider);

public readonly record struct SocialLastAuthMethod(string Provider);

public readonly union SocialUnlinkOutcome(SocialIdentityUnlinkedResponse, SocialIdentityNotLinked, SocialLastAuthMethod, UserNotFound, SystemStorageError);

public readonly record struct OidcUserClaims(UserInfo User, bool EmailVerified);

public readonly union AuthUserClaimsOutcome(OidcUserClaims, UserNotFound, SystemStorageError);

public sealed partial class AuthStore(
    DocumentEngine engine,
    CryptoService crypto,
    ServerConfig config,
    TimeProvider timeProvider,
    AuthHardeningConfig hardening,
    AuthLedger ledger,
    FeatureGateStore features,
    RevokedCredentials revoked) : IDisposable, IServerInitializer
{
    async ValueTask<StartupOutcome> IServerInitializer.InitializeServerAsync(CancellationToken cancellationToken) =>
        await InitializeAsync(cancellationToken) switch
        {
            AuthReady => new StartupReady(),
            AuthInitializeFailed failed => new StartupFailed(failed.Component, failed.Reason),
        };
    private const string SystemDb = SystemStore.SystemDb;
    private const string UsersCol = "users";
    private const string SessionsCol = "sessions";
    private const string ProjectsCol = "projects";
    private const string SigningKeysCol = "signing_keys";
    public const string OAuthClientsCol = "oauth_clients";
    public const string OAuthCodesCol = "oauth_codes";
    public const string RefreshTokensCol = "oauth_refresh_tokens";
    private const string SocialAccountsCol = "social_accounts";
    private const string SocialStatesCol = "social_states";
    private const string ExpectedUserIdField = "expected_user_id";
    private const string ConsumedConsentsCol = "oauth_consumed_consents";
    private const string FamilyIdField = "family_id";
    private const string ParentTokenIdField = "parent_token_id";

    private readonly record struct NoMatchingDocument(string Collection);

    private readonly union FindOneResult(StoredDocument, NoMatchingDocument, SystemStorageError);

    private readonly union FindManyResult(IReadOnlyList<StoredDocument>, SystemStorageError);

    private readonly union InsertResult(StoredDocument, UniqueConstraintFailure, SystemStorageError);

    private readonly union UpdateResult(StoredDocument, DocumentNotFound, SystemStorageError);

    private readonly union RemoveResult(DocumentDeleted, DocumentNotFound, SystemStorageError);

    private readonly union PurgeOutcome(int, SystemStorageError);

    public async ValueTask<AuthInitializeOutcome> InitializeAsync(CancellationToken cancellationToken)
    {
        CreateCollectionRequest[] collections =
        [
            FeatureGateStore.Definition(),
            new(
                SigningKeysCol,
                CollectionMode.Schema,
                [
                    new FieldDefinition("kid", FieldType.Text, Required: true, Unique: true),
                    new FieldDefinition("algorithm", FieldType.Text, Required: true),
                    new FieldDefinition("public_jwk", FieldType.Json, Required: true),
                    new FieldDefinition("encrypted_private_pem", FieldType.Text, Required: true),
                    new FieldDefinition("active", FieldType.Bool, Required: true),
                ]),
            new(
                OAuthClientsCol,
                CollectionMode.Schema,
                [
                    new FieldDefinition("project_id", FieldType.Ref, Required: true, RefCollection: ProjectsCol, OnDelete: OnDeleteAction.Cascade),
                    new FieldDefinition("client_id", FieldType.Text, Required: true, Unique: true),
                    new FieldDefinition("client_secret_hash", FieldType.Text, Required: true),
                    new FieldDefinition("name", FieldType.Text, Required: true),
                    new FieldDefinition("redirect_uris", FieldType.Json, Required: true),
                    new FieldDefinition("scopes", FieldType.Text, Required: true),
                    new FieldDefinition("is_public", FieldType.Bool, Required: true),
                ]),
            new(
                OAuthCodesCol,
                CollectionMode.Schema,
                [
                    new FieldDefinition("code_hash", FieldType.Text, Required: true, Unique: true),
                    new FieldDefinition("client_id", FieldType.Text, Required: true),
                    new FieldDefinition("user_id", FieldType.Ref, Required: true, RefCollection: UsersCol, OnDelete: OnDeleteAction.Cascade),
                    new FieldDefinition("redirect_uri", FieldType.Text, Required: true),
                    new FieldDefinition("scope", FieldType.Text, Required: true),
                    new FieldDefinition("code_challenge", FieldType.Text, Required: true),
                    new FieldDefinition("code_challenge_method", FieldType.Text, Required: true),
                    new FieldDefinition("nonce", FieldType.Text),
                    new FieldDefinition("expires_at", FieldType.DateTime, Required: true),
                    new FieldDefinition("consumed", FieldType.Bool, Required: true),
                ]),
            new(
                RefreshTokensCol,
                CollectionMode.Schema,
                [
                    new FieldDefinition("token_hash", FieldType.Text, Required: true, Unique: true),
                    new FieldDefinition("client_id", FieldType.Text, Required: true),
                    new FieldDefinition("user_id", FieldType.Ref, Required: true, RefCollection: UsersCol, OnDelete: OnDeleteAction.Cascade),
                    new FieldDefinition("scope", FieldType.Text, Required: true),
                    new FieldDefinition("expires_at", FieldType.DateTime, Required: true),
                    new FieldDefinition("revoked", FieldType.Bool, Required: true),
                    new FieldDefinition(FamilyIdField, FieldType.Text),
                ]),
            new(
                SocialAccountsCol,
                CollectionMode.Schema,
                [
                    new FieldDefinition("user_id", FieldType.Ref, Required: true, RefCollection: UsersCol, OnDelete: OnDeleteAction.Cascade),
                    new FieldDefinition("provider", FieldType.Text, Required: true, AllowedValues: [SocialAuthAdapter.Google, SocialAuthAdapter.GitHub]),
                    new FieldDefinition("provider_user_id", FieldType.Text, Required: true),
                    new FieldDefinition("email", FieldType.Text, Required: true),
                    new FieldDefinition("email_verified", FieldType.Bool, Required: true),
                ],
                [
                    new IndexDefinition("provider_subject", ["provider", "provider_user_id"], Unique: true),
                ]),
            new(
                SocialStatesCol,
                CollectionMode.Schema,
                [
                    new FieldDefinition("state_hash", FieldType.Text, Required: true, Unique: true),
                    new FieldDefinition("provider", FieldType.Text, Required: true),
                    new FieldDefinition("code_verifier", FieldType.Text, Required: true),
                    new FieldDefinition("return_url", FieldType.Text),
                    new FieldDefinition(ExpectedUserIdField, FieldType.Text),
                    new FieldDefinition("expires_at", FieldType.DateTime, Required: true),
                ]),
            new(
                ConsumedConsentsCol,
                CollectionMode.Schema,
                [
                    new FieldDefinition("jti", FieldType.Text, Required: true, Unique: true),
                    new FieldDefinition("expires_at", FieldType.DateTime, Required: true),
                ]),
            .. MailTokenCollections(),
            .. PasswordlessCollections(),
            .. EmailChangeCollections(),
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
                return new AuthInitializeFailed(nameof(AuthStore), failure);
            }
        }

        return await MigrateAsync(cancellationToken);
    }

    public async ValueTask<AuthUserClaimsOutcome> GetUserClaimsAsync(string userId, CancellationToken cancellationToken)
    {
        var found = await engine.GetDocumentAsync(SystemDb, UsersCol, userId, cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument doc => await ClaimsUnlessDeletedAsync(doc, cancellationToken),
            DocumentNotFound => new UserNotFound(userId),
            EngineValidationFailure => new UserNotFound(userId),
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<AuthUserLookupOutcome> GetUserByIdAsync(string userId, CancellationToken cancellationToken)
    {
        var found = await engine.GetDocumentAsync(SystemDb, UsersCol, userId, cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument doc => await UserUnlessDeletedAsync(doc, cancellationToken),
            DocumentNotFound => new UserNotFound(userId),
            EngineValidationFailure => new UserNotFound(userId),
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<AuthUserClaimsOutcome> ClaimsUnlessDeletedAsync(StoredDocument doc, CancellationToken cancellationToken) =>
        await ledger.IsUserDeletedAsync(doc.Id, cancellationToken) switch
        {
            bool gone when gone => new UserNotFound(doc.Id),
            bool => new OidcUserClaims(ToUserInfo(doc), GetOptionalBool(doc, "email_verified")),
            SystemStorageError s => s,
        };

    private async ValueTask<AuthUserLookupOutcome> UserUnlessDeletedAsync(StoredDocument doc, CancellationToken cancellationToken) =>
        await ledger.IsUserDeletedAsync(doc.Id, cancellationToken) switch
        {
            bool gone when gone => new UserNotFound(doc.Id),
            bool => ToUserInfo(doc),
            SystemStorageError s => s,
        };

    public async ValueTask<SigningKeyListOutcome> ListActiveSigningKeysAsync(CancellationToken cancellationToken)
    {
        var found = await FindManyAsync(SigningKeysCol, new QueryRequest(Where: Eq("active", true), Limit: 50), cancellationToken);
        return found switch
        {
            IReadOnlyList<StoredDocument> docs => (IReadOnlyList<StoredSigningKey>)docs
                .Select(ToSigningKey)
                .OrderByDescending(key => key.CreatedAt)
                .ToArray(),
            SystemStorageError s => s,
        };
    }

    public async ValueTask<SigningKeySaveOutcome> SaveSigningKeyAsync(
        JwkKey publicJwk,
        string encryptedPrivatePem,
        CancellationToken cancellationToken)
    {
        var payload = Payload(writer =>
        {
            writer.WriteString("kid", publicJwk.Kid);
            writer.WriteString("algorithm", publicJwk.Alg);
            writer.WritePropertyName("public_jwk");
            JsonSerializer.Serialize(writer, publicJwk, ServerJson.Options);
            writer.WriteString("encrypted_private_pem", encryptedPrivatePem);
            writer.WriteBoolean("active", true);
        });
        var inserted = await InsertAsync(SigningKeysCol, payload, cancellationToken);
        return inserted switch
        {
            StoredDocument doc => ToSigningKey(doc),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            SystemStorageError s => s,
        };
    }

    private bool IsExpired(StoredDocument doc) =>
        !DateTimeOffset.TryParse(GetString(doc, "expires_at"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var expiresAt)
        || expiresAt <= timeProvider.GetUtcNow();

    private async ValueTask<FindOneResult> FindOneAsync(string collection, FilterNode filter, CancellationToken cancellationToken)
    {
        var found = await engine.QueryAsync(SystemDb, collection, new QueryRequest(Where: filter, Limit: 1), cancellationToken);
        return found switch
        {
            QueryResponse r when r.Items.Count == 1 => r.Items[0],
            QueryResponse => new NoMatchingDocument(collection),
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<FindManyResult> FindManyAsync(string collection, QueryRequest query, CancellationToken cancellationToken)
    {
        var found = await engine.QueryAsync(SystemDb, collection, query, cancellationToken);
        return found switch
        {
            QueryResponse r => r.Items,
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<InsertResult> InsertAsync(string collection, JsonElement payload, CancellationToken cancellationToken)
    {
        var inserted = await engine.InsertDocumentAsync(SystemDb, collection, payload, cancellationToken: cancellationToken);
        return inserted switch
        {
            StoredDocument doc => doc,
            UniqueConstraintFailure u => u,
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            DocumentNotFound dnf => new SystemStorageError($"Document '{dnf.Id}' not found in '{dnf.Collection}'."),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<UpdateResult> UpdateAsync(string collection, string id, JsonElement payload, CancellationToken cancellationToken)
    {
        var updated = await engine.UpdateDocumentAsync(SystemDb, collection, id, payload, partial: true, cancellationToken: cancellationToken);
        return updated switch
        {
            StoredDocument doc => doc,
            DocumentNotFound dnf => dnf,
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<RemoveResult> RemoveAsync(string collection, string id, CancellationToken cancellationToken)
    {
        var removed = await engine.DeleteDocumentAsync(SystemDb, collection, id, cancellationToken);
        return removed switch
        {
            DocumentDeleted deleted => deleted,
            DocumentNotFound dnf => dnf,
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private static UserInfo ToUserInfo(StoredDocument doc) =>
        new(doc.Id, GetString(doc, "email"), GetString(doc, "name"), doc.CreatedAt, GetOptionalBool(doc, "email_verified"));

    private static StoredSigningKey ToSigningKey(StoredDocument doc) =>
        new(GetString(doc, "kid"), GetString(doc, "algorithm"), GetString(doc, "encrypted_private_pem"), doc.CreatedAt);

    private static FilterNode Eq(string field, string value) =>
        new(FilterOperator.Eq, field, JsonSerializer.SerializeToElement(value, ServerJson.Options));

    private static FilterNode Eq(string field, bool value) =>
        new(FilterOperator.Eq, field, JsonSerializer.SerializeToElement(value, ServerJson.Options));

    private static string FormatTimestamp(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static string GetString(StoredDocument doc, string field) =>
        doc.Data.TryGetValue(field, out var el) && el.ValueKind == JsonValueKind.String && el.GetString() is { } text
            ? text
            : throw new UnreachableException($"Missing string field '{field}'.");

    private static string? GetOptionalString(StoredDocument doc, string field) =>
        doc.Data.TryGetValue(field, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static bool GetBool(StoredDocument doc, string field) =>
        doc.Data.TryGetValue(field, out var el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? el.GetBoolean()
            : throw new UnreachableException($"Missing boolean field '{field}'.");

    private static bool GetOptionalBool(StoredDocument doc, string field) =>
        doc.Data.TryGetValue(field, out var el) && el.ValueKind == JsonValueKind.True;

    private static string[] GetStringArray(StoredDocument doc, string field) =>
        doc.Data.TryGetValue(field, out var el) && el.ValueKind == JsonValueKind.Array
            ? el.EnumerateArray().Select(item => item.GetString()).OfType<string>().ToArray()
            : throw new UnreachableException($"Missing array field '{field}'.");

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
