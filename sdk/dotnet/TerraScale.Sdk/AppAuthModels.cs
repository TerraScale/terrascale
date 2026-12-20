using System.Text;
using System.Text.Json.Serialization;

namespace TerraScale.Sdk;

public sealed record AppAuthClientInfo(
    string Id,
    string Name,
    string Issuer,
    IReadOnlyList<string> RedirectUris,
    IReadOnlyList<string> Scopes,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? PreviousSecretExpiresAt = null,
    int RefreshTokenLifetimeSeconds = 0,
    int RefreshTokenIdleSeconds = 0,
    string? BackchannelLogoutUri = null);

public sealed record AppAuthClientCredentials(AppAuthClientInfo Client, string ClientSecret)
{
    private bool PrintMembers(StringBuilder builder) => SdkRedaction.Print(
        builder, (nameof(Client), Client), (nameof(ClientSecret), SdkRedaction.Secret(ClientSecret)));
}

public sealed record CreateAppAuthClientRequest(
    string Name,
    IReadOnlyList<string> RedirectUris,
    IReadOnlyList<string>? Scopes = null,
    int? RefreshTokenLifetimeSeconds = null,
    int? RefreshTokenIdleSeconds = null,
    string? BackchannelLogoutUri = null);

public sealed record UpdateAppAuthClientRequest(
    string? Name = null,
    IReadOnlyList<string>? RedirectUris = null,
    IReadOnlyList<string>? Scopes = null,
    int? RefreshTokenLifetimeSeconds = null,
    int? RefreshTokenIdleSeconds = null,
    string? BackchannelLogoutUri = null);

public sealed record RotateAppAuthClientSecretRequest(int? GraceSeconds = null);

public sealed record DeletedAppAuthClient(string Id);

public sealed record AppUserRecord(
    string Id,
    string Email,
    bool EmailVerified,
    bool Disabled,
    DateTimeOffset CreatedAt,
    DateTimeOffset? DisabledAt,
    DateTimeOffset? LastSignInAt,
    int ActiveSessions);

public sealed record AppUserPage(IReadOnlyList<AppUserRecord> Items, string? NextCursor = null);

public sealed record AppUserSession(string Sid, bool Active, DateTimeOffset? AuthTime = null, DateTimeOffset? ExpiresAt = null);

public sealed record AppAuthSigningKey(string Kid, string Status, DateTimeOffset? RetiresAt = null);

public sealed record RotateAppAuthSigningKeyRequest(bool RetirePrevious = false);

public sealed record AppAuthSigningKeys(IReadOnlyList<AppAuthSigningKey> Items, DateTimeOffset? RotatedAt, DateTimeOffset RotatableAt);

public sealed record AppUserSessionList(string UserId, IReadOnlyList<AppUserSession> Items);

public sealed record AppAuthDiscovery(
    [property: JsonPropertyName("issuer")] string Issuer,
    [property: JsonPropertyName("authorization_endpoint")] string AuthorizationEndpoint,
    [property: JsonPropertyName("token_endpoint")] string TokenEndpoint,
    [property: JsonPropertyName("userinfo_endpoint")] string UserInfoEndpoint,
    [property: JsonPropertyName("jwks_uri")] string JwksUri,
    [property: JsonPropertyName("revocation_endpoint")] string RevocationEndpoint,
    [property: JsonPropertyName("introspection_endpoint")] string IntrospectionEndpoint,
    [property: JsonPropertyName("scopes_supported")] IReadOnlyList<string> ScopesSupported,
    [property: JsonPropertyName("id_token_signing_alg_values_supported")] IReadOnlyList<string> IdTokenSigningAlgValuesSupported,
    [property: JsonPropertyName("prompt_values_supported")] IReadOnlyList<string> PromptValuesSupported);

public sealed record AppAuthTokens(
    [property: JsonPropertyName("access_token")] string AccessToken,
    [property: JsonPropertyName("token_type")] string TokenType,
    [property: JsonPropertyName("expires_in")] long ExpiresIn,
    [property: JsonPropertyName("id_token")] string IdToken,
    [property: JsonPropertyName("scope")] string Scope,
    [property: JsonPropertyName("refresh_token")] string? RefreshToken = null,
    [property: JsonPropertyName("refresh_token_expires_in")] long? RefreshTokenExpiresIn = null)
{
    private bool PrintMembers(StringBuilder builder) => SdkRedaction.Print(
        builder,
        (nameof(AccessToken), SdkRedaction.Secret(AccessToken)),
        (nameof(TokenType), TokenType),
        (nameof(ExpiresIn), ExpiresIn),
        (nameof(IdToken), SdkRedaction.Secret(IdToken)),
        (nameof(Scope), Scope),
        (nameof(RefreshToken), SdkRedaction.Secret(RefreshToken)),
        (nameof(RefreshTokenExpiresIn), RefreshTokenExpiresIn));
}

public sealed record AppAuthUserInfo(
    [property: JsonPropertyName("sub")] string Subject,
    [property: JsonPropertyName("email")] string? Email = null,
    [property: JsonPropertyName("email_verified")] bool? EmailVerified = null);

public sealed record AppAuthIntrospection(
    [property: JsonPropertyName("active")] bool Active,
    [property: JsonPropertyName("sub")] string? Subject = null,
    [property: JsonPropertyName("client_id")] string? ClientId = null,
    [property: JsonPropertyName("scope")] string? Scope = null,
    [property: JsonPropertyName("exp")] long? ExpiresAt = null,
    [property: JsonPropertyName("iat")] long? IssuedAt = null,
    [property: JsonPropertyName("auth_time")] long? AuthTime = null,
    [property: JsonPropertyName("sid")] string? SessionId = null);

public sealed record AppAuthRevoked;

public sealed record AppAuthAuthorization(Uri Url, string State, string Nonce, string CodeVerifier)
{
    private bool PrintMembers(StringBuilder builder) => SdkRedaction.Print(
        builder, (nameof(Url), Url), (nameof(State), State), (nameof(Nonce), Nonce), (nameof(CodeVerifier), SdkRedaction.Secret(CodeVerifier)));
}

internal sealed record AppAuthProtocolError(
    [property: JsonPropertyName("error")] string? Error = null,
    [property: JsonPropertyName("error_description")] string? Description = null);

public readonly union ListAppAuthClientsOutcome(IReadOnlyList<AppAuthClientInfo>, ApiFailure) : ISdkOutcome<ListAppAuthClientsOutcome>
{
    static ListAppAuthClientsOutcome ISdkOutcome<ListAppAuthClientsOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union AppAuthClientOutcome(AppAuthClientInfo, ApiFailure) : ISdkOutcome<AppAuthClientOutcome>
{
    static AppAuthClientOutcome ISdkOutcome<AppAuthClientOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union AppAuthClientCredentialsOutcome(AppAuthClientCredentials, ApiFailure) : ISdkOutcome<AppAuthClientCredentialsOutcome>
{
    static AppAuthClientCredentialsOutcome ISdkOutcome<AppAuthClientCredentialsOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union DeleteAppAuthClientOutcome(DeletedAppAuthClient, ApiFailure) : ISdkOutcome<DeleteAppAuthClientOutcome>
{
    static DeleteAppAuthClientOutcome ISdkOutcome<DeleteAppAuthClientOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union AppUserPageOutcome(AppUserPage, ApiFailure) : ISdkOutcome<AppUserPageOutcome>
{
    static AppUserPageOutcome ISdkOutcome<AppUserPageOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union AppUserOutcome(AppUserRecord, ApiFailure) : ISdkOutcome<AppUserOutcome>
{
    static AppUserOutcome ISdkOutcome<AppUserOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union AppUserSessionListOutcome(AppUserSessionList, ApiFailure) : ISdkOutcome<AppUserSessionListOutcome>
{
    static AppUserSessionListOutcome ISdkOutcome<AppUserSessionListOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union AppAuthSigningKeysOutcome(AppAuthSigningKeys, ApiFailure) : ISdkOutcome<AppAuthSigningKeysOutcome>
{
    static AppAuthSigningKeysOutcome ISdkOutcome<AppAuthSigningKeysOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union AppUserSessionOutcome(AppUserSession, ApiFailure) : ISdkOutcome<AppUserSessionOutcome>
{
    static AppUserSessionOutcome ISdkOutcome<AppUserSessionOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union AppAuthDiscoveryOutcome(AppAuthDiscovery, ApiFailure);

public readonly union AppAuthTokenOutcome(AppAuthTokens, ApiFailure);

public readonly union AppAuthUserInfoOutcome(AppAuthUserInfo, ApiFailure);

public readonly union AppAuthIntrospectionOutcome(AppAuthIntrospection, ApiFailure);

public readonly union AppAuthRevokeOutcome(AppAuthRevoked, ApiFailure);
