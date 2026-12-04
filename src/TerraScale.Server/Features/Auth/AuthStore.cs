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

public readonly record struct SocialStateGrant(string Provider, string CodeVerifier, string? ReturnUrl);

public readonly record struct SocialStateInvalid(string Reason);

public readonly union SocialStateConsumeOutcome(SocialStateGrant, SocialStateInvalid, SystemStorageError);

public readonly record struct SocialEmailUnverified(string Provider);

public readonly record struct SocialEmailConflict(string Provider, string Email);

public readonly union SocialLoginOutcome(AuthResponse, SocialEmailUnverified, SocialEmailConflict, SystemConflict, SystemStorageError);

public readonly record struct OidcUserClaims(UserInfo User, bool EmailVerified);

public readonly union AuthUserClaimsOutcome(OidcUserClaims, UserNotFound, SystemStorageError);

public sealed partial class AuthStore(DocumentEngine engine, CryptoService crypto, ServerConfig config, TimeProvider timeProvider)
{
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(30);

    private const string SystemDb = SystemStore.SystemDb;
    private const string UsersCol = "users";
    private const string SessionsCol = "sessions";
    private const string ProjectsCol = "projects";
    private const string SigningKeysCol = "signing_keys";
    private const string OAuthClientsCol = "oauth_clients";
    private const string OAuthCodesCol = "oauth_codes";
    private const string RefreshTokensCol = "oauth_refresh_tokens";
    private const string SocialAccountsCol = "social_accounts";
    private const string SocialStatesCol = "social_states";
    private const string FamilyIdField = "family_id";

    private readonly record struct NoMatchingDocument(string Collection);

    private readonly union FindOneResult(StoredDocument, NoMatchingDocument, SystemStorageError);

    private readonly union FindManyResult(IReadOnlyList<StoredDocument>, SystemStorageError);

    private readonly union InsertResult(StoredDocument, UniqueConstraintFailure, SystemStorageError);

    private readonly union UpdateResult(StoredDocument, DocumentNotFound, SystemStorageError);

    private readonly union RemoveResult(DocumentDeleted, DocumentNotFound, SystemStorageError);

    public async ValueTask<AuthInitializeOutcome> InitializeAsync(CancellationToken cancellationToken)
    {
        CreateCollectionRequest[] collections =
        [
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
                    new FieldDefinition("expires_at", FieldType.DateTime, Required: true),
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
                return new AuthInitializeFailed(nameof(AuthStore), failure);
            }
        }

        return await EnsureRefreshFamilyFieldAsync(cancellationToken);
    }

    public async ValueTask<AuthUserClaimsOutcome> GetUserClaimsAsync(string userId, CancellationToken cancellationToken)
    {
        var found = await engine.GetDocumentAsync(SystemDb, UsersCol, userId, cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument doc => new OidcUserClaims(ToUserInfo(doc), GetOptionalBool(doc, "email_verified")),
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
            StoredDocument doc => ToUserInfo(doc),
            DocumentNotFound => new UserNotFound(userId),
            EngineValidationFailure => new UserNotFound(userId),
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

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

    public async ValueTask<SocialStateCreateOutcome> CreateSocialStateAsync(
        string provider,
        string? returnUrl,
        CancellationToken cancellationToken)
    {
        var state = crypto.GenerateUrlSafeToken(32);
        var verifier = crypto.GenerateUrlSafeToken(32);
        var challenge = CryptoService.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var payload = Payload(writer =>
        {
            writer.WriteString("state_hash", crypto.HashToken(state));
            writer.WriteString("provider", provider);
            writer.WriteString("code_verifier", crypto.EncryptSecret(verifier));
            if (returnUrl is not null)
            {
                writer.WriteString("return_url", returnUrl);
            }
            writer.WriteString("expires_at", FormatTimestamp(timeProvider.GetUtcNow().Add(config.Oidc.AuthCodeLifetime)));
        });
        var inserted = await InsertAsync(SocialStatesCol, payload, cancellationToken);
        return inserted switch
        {
            StoredDocument => new IssuedSocialState(state, challenge),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            SystemStorageError s => s,
        };
    }

    public async ValueTask<SocialStateConsumeOutcome> ConsumeSocialStateAsync(
        string provider,
        string state,
        CancellationToken cancellationToken)
    {
        var found = await FindOneAsync(SocialStatesCol, Eq("state_hash", crypto.HashToken(state)), cancellationToken);
        return found switch
        {
            StoredDocument doc => await RedeemSocialStateAsync(doc, provider, cancellationToken),
            NoMatchingDocument => new SocialStateInvalid("Sign-in state is invalid or was already used."),
            SystemStorageError s => s,
        };
    }

    public async ValueTask<SocialLoginOutcome> FindOrLinkSocialUserAsync(
        string provider,
        string providerUserId,
        string email,
        bool emailVerified,
        string name,
        CancellationToken cancellationToken)
    {
        if (!emailVerified)
        {
            return new SocialEmailUnverified(provider);
        }

        var normalizedEmail = email.Trim().ToLowerInvariant();
        var filter = new FilterNode(
            FilterOperator.And,
            Children:
            [
                Eq("provider", provider),
                Eq("provider_user_id", providerUserId),
            ]);
        var linked = await FindOneAsync(SocialAccountsCol, filter, cancellationToken);
        return linked switch
        {
            StoredDocument account => await SignInLinkedUserAsync(GetString(account, "user_id"), cancellationToken),
            NoMatchingDocument => await LinkByEmailAsync(provider, providerUserId, normalizedEmail, name, cancellationToken),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<SocialStateConsumeOutcome> RedeemSocialStateAsync(
        StoredDocument doc,
        string provider,
        CancellationToken cancellationToken)
    {
        var removed = await RemoveAsync(SocialStatesCol, doc.Id, cancellationToken);
        return removed switch
        {
            DocumentDeleted => ValidateSocialState(doc, provider),
            DocumentNotFound => new SocialStateInvalid("Sign-in state is invalid or was already used."),
            SystemStorageError s => s,
        };
    }

    private SocialStateConsumeOutcome ValidateSocialState(StoredDocument doc, string provider)
    {
        if (!string.Equals(GetString(doc, "provider"), provider, StringComparison.Ordinal))
        {
            return new SocialStateInvalid("Sign-in state was issued for another provider.");
        }
        if (IsExpired(doc))
        {
            return new SocialStateInvalid("Sign-in state expired.");
        }

        var decrypted = crypto.DecryptSecret(GetString(doc, "code_verifier"));
        return decrypted switch
        {
            string verifier => new SocialStateGrant(provider, verifier, GetOptionalString(doc, "return_url")),
            SecretDecryptFailed failed => new SocialStateInvalid(failed.Reason),
        };
    }

    private async ValueTask<SocialLoginOutcome> SignInLinkedUserAsync(string userId, CancellationToken cancellationToken)
    {
        var user = await GetUserByIdAsync(userId, cancellationToken);
        return user switch
        {
            UserInfo info => await IssueSessionAsync(info, cancellationToken),
            UserNotFound missing => new SystemStorageError($"Linked user '{missing.UserId}' no longer exists."),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<SocialLoginOutcome> LinkByEmailAsync(
        string provider,
        string providerUserId,
        string email,
        string name,
        CancellationToken cancellationToken)
    {
        var existing = await FindOneAsync(UsersCol, Eq("email", email), cancellationToken);
        return existing switch
        {
            StoredDocument userDoc when !GetOptionalBool(userDoc, "email_verified") => new SocialEmailConflict(provider, email),
            StoredDocument userDoc => await LinkAndSignInAsync(ToUserInfo(userDoc), provider, providerUserId, cancellationToken),
            NoMatchingDocument => await CreateSocialUserAsync(provider, providerUserId, email, name, cancellationToken),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<SocialLoginOutcome> CreateSocialUserAsync(
        string provider,
        string providerUserId,
        string email,
        string name,
        CancellationToken cancellationToken)
    {
        var displayName = name.Trim() is { Length: > 0 } trimmed ? trimmed : email.Split('@')[0];
        var payload = Payload(writer =>
        {
            writer.WriteString("email", email);
            writer.WriteString("name", displayName);
            writer.WriteString("password_hash", string.Empty);
            writer.WriteBoolean("email_verified", true);
        });
        var inserted = await InsertAsync(UsersCol, payload, cancellationToken);
        return inserted switch
        {
            StoredDocument doc => await LinkAndSignInAsync(ToUserInfo(doc), provider, providerUserId, cancellationToken),
            UniqueConstraintFailure => new SystemConflict("An account with this email already exists."),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<SocialLoginOutcome> LinkAndSignInAsync(
        UserInfo user,
        string provider,
        string providerUserId,
        CancellationToken cancellationToken)
    {
        var payload = Payload(writer =>
        {
            writer.WriteString("user_id", user.Id);
            writer.WriteString("provider", provider);
            writer.WriteString("provider_user_id", providerUserId);
            writer.WriteString("email", user.Email);
            writer.WriteBoolean("email_verified", true);
        });
        var inserted = await InsertAsync(SocialAccountsCol, payload, cancellationToken);
        return inserted switch
        {
            StoredDocument => await IssueSessionAsync(user, cancellationToken),
            UniqueConstraintFailure => new SystemConflict("This social account is already linked to a user."),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<SocialLoginOutcome> IssueSessionAsync(UserInfo user, CancellationToken cancellationToken)
    {
        var rawToken = crypto.GenerateSecretToken("ts_sess");
        var payload = Payload(writer =>
        {
            writer.WriteString("user_id", user.Id);
            writer.WriteString("token_hash", crypto.HashToken(rawToken));
            writer.WriteString("expires_at", FormatTimestamp(timeProvider.GetUtcNow().Add(SessionLifetime)));
        });
        var inserted = await InsertAsync(SessionsCol, payload, cancellationToken);
        return inserted switch
        {
            StoredDocument => new AuthResponse(rawToken, user),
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
        new(doc.Id, GetString(doc, "email"), GetString(doc, "name"), doc.CreatedAt);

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
