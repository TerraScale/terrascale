using System.Text;
using System.Text.Json.Serialization;

namespace TerraScale;

public sealed record HealthResponse(string Status, string Region, string Node)
{
    public bool Limited { get; init; }
}

public static class RegionStatuses
{
    public const string Healthy = "healthy";

    public const string Unreachable = "unreachable";

    public const string Pending = "pending";
}

public sealed record RegionPeer(string Region, string Name, string Url, string Status)
{
    [JsonIgnore]
    public bool IsHealthy => string.Equals(Status, RegionStatuses.Healthy, StringComparison.Ordinal);
}

public sealed record DiscoveryEndpoints(
    string Auth,
    [property: JsonPropertyName("oAuth")] string? OAuth,
    string? OidcConfiguration,
    string? Jwks,
    string Projects,
    string? Billing,
    string Discovery,
    string? Regions,
    string Docs,
    string? OpenApi)
{
    [JsonPropertyName("openidConfiguration")]
    public string? OpenidConfigurationAlias { get; init; }

    [JsonIgnore]
    public string? OpenidConfiguration => OpenidConfigurationAlias ?? OidcConfiguration;
}

public sealed record DiscoveryResponse(
    string Service,
    string Region,
    string Node,
    string PublicUrl,
    IReadOnlyList<RegionPeer> Regions,
    DiscoveryEndpoints Endpoints)
{
    public DiscoveryCapabilities? Capabilities { get; init; }

    public IReadOnlyList<string>? Warnings { get; init; }
}

public sealed record OpenIdConfiguration(
    [property: JsonPropertyName("issuer")] string Issuer,
    [property: JsonPropertyName("authorization_endpoint")] string AuthorizationEndpoint,
    [property: JsonPropertyName("token_endpoint")] string TokenEndpoint,
    [property: JsonPropertyName("userinfo_endpoint")] string UserInfoEndpoint,
    [property: JsonPropertyName("jwks_uri")] string JwksUri,
    [property: JsonPropertyName("response_types_supported")] IReadOnlyList<string> ResponseTypesSupported,
    [property: JsonPropertyName("subject_types_supported")] IReadOnlyList<string> SubjectTypesSupported,
    [property: JsonPropertyName("id_token_signing_alg_values_supported")] IReadOnlyList<string> IdTokenSigningAlgValuesSupported,
    [property: JsonPropertyName("scopes_supported")] IReadOnlyList<string> ScopesSupported,
    [property: JsonPropertyName("token_endpoint_auth_methods_supported")] IReadOnlyList<string> TokenEndpointAuthMethodsSupported,
    [property: JsonPropertyName("grant_types_supported")] IReadOnlyList<string> GrantTypesSupported,
    [property: JsonPropertyName("code_challenge_methods_supported")] IReadOnlyList<string> CodeChallengeMethodsSupported,
    [property: JsonPropertyName("claims_supported")] IReadOnlyList<string> ClaimsSupported)
{
    [JsonPropertyName("revocation_endpoint")]
    public string? RevocationEndpoint { get; init; }

    [JsonPropertyName("revocation_endpoint_auth_methods_supported")]
    public IReadOnlyList<string>? RevocationEndpointAuthMethodsSupported { get; init; }
}

public sealed record JsonWebKey(
    [property: JsonPropertyName("kty")] string Kty,
    [property: JsonPropertyName("use")] string Use,
    [property: JsonPropertyName("alg")] string Alg,
    [property: JsonPropertyName("kid")] string Kid,
    [property: JsonPropertyName("n")] string Modulus,
    [property: JsonPropertyName("e")] string Exponent);

public sealed record JsonWebKeySet([property: JsonPropertyName("keys")] IReadOnlyList<JsonWebKey> Keys);

public sealed record RegisterRequest(string Email, string Password, string Name)
{
    private bool PrintMembers(StringBuilder builder) =>
        SdkRedaction.Print(builder, (nameof(Email), Email), (nameof(Password), SdkRedaction.Secret(Password)), (nameof(Name), Name));
}

public sealed record LoginRequest(string Email, string Password)
{
    private bool PrintMembers(StringBuilder builder) =>
        SdkRedaction.Print(builder, (nameof(Email), Email), (nameof(Password), SdkRedaction.Secret(Password)));
}

public sealed record UserInfo(string Id, string Email, string Name, DateTimeOffset CreatedAt, bool EmailVerified = false);

public sealed record AuthResponse(string Token, UserInfo User)
{
    private bool PrintMembers(StringBuilder builder) =>
        SdkRedaction.Print(builder, (nameof(Token), SdkRedaction.Secret(Token)), (nameof(User), User));
}

public sealed record LogoutResponse(bool SignedOut);

public sealed record CreateProjectRequest(string Name);

public sealed record ProjectInfo(string Id, string Name, string OwnerId, DateTimeOffset CreatedAt)
{
    public string? Role { get; init; }

    public bool IsPersonal { get; init; }

    public bool IsPlatform { get; init; }
}

public sealed record CreateApiKeyRequest(string Name)
{
    public IReadOnlyList<string>? Scopes { get; init; }

    public DateTimeOffset? ExpiresAt { get; init; }

    public bool LegacyFullAccess { get; init; }
    public ApiKeyTenants? Tenants { get; init; }

    public bool? ProjectDatabases { get; init; }
}

public sealed record UpdateApiKeyRequest
{
    public IReadOnlyList<string>? Scopes { get; init; }

    public bool LegacyFullAccess { get; init; }
    public ApiKeyTenants? Tenants { get; init; }

    public bool? ProjectDatabases { get; init; }
}

public sealed record ApiKeyTenants(string Mode)
{
    public const string All = "all";
    public const string None = "none";
    public const string Selected = "selected";

    public IReadOnlyList<string>? Ids { get; init; }

    public IReadOnlyList<string>? Types { get; init; }

    public IReadOnlyList<string>? ExternalIdPrefixes { get; init; }

    public bool Derived { get; init; }

    public static ApiKeyTenants AllTenants { get; } = new(All);

    public static ApiKeyTenants NoTenants { get; } = new(None);

    public static ApiKeyTenants Choose(
        IReadOnlyList<string>? ids = null,
        IReadOnlyList<string>? types = null,
        IReadOnlyList<string>? externalIdPrefixes = null) =>
        new(Selected) { Ids = ids, Types = types, ExternalIdPrefixes = externalIdPrefixes };
}

public sealed record ApiKeyInfo(string Id, string ProjectId, string Name, string Prefix, DateTimeOffset CreatedAt)
{
    public IReadOnlyList<string>? Scopes { get; init; }

    public DateTimeOffset? ExpiresAt { get; init; }

    public DateTimeOffset? LastUsedAt { get; init; }

    public bool LegacyFullAccess { get; init; }
    public ApiKeyTenants? Tenants { get; init; }

    public bool ProjectDatabases { get; init; } = true;

    public bool TenantTokens { get; init; }
}

public sealed record KeyTenantReach(string TenantId, string TenantType, string Via, DateTimeOffset FirstAt, DateTimeOffset LastAt);

public sealed record KeyTenantReachResponse(string KeyId, IReadOnlyList<KeyTenantReach> Items, int RetentionDays)
{
    public bool Incomplete { get; init; }
}

public sealed record IssueTenantTokenRequest(string TenantId)
{
    public IReadOnlyList<string>? Scopes { get; init; }

    public int? TtlSeconds { get; init; }
}

public sealed record TenantTokenResponse(string Token, string TenantId, IReadOnlyList<string> Scopes, DateTimeOffset ExpiresAt)
{
    private bool PrintMembers(StringBuilder builder) =>
        SdkRedaction.Print(builder, (nameof(Token), SdkRedaction.Secret(Token)), (nameof(TenantId), TenantId), (nameof(ExpiresAt), ExpiresAt));
}

public sealed record CurrentKeyInfo(
    string KeyId,
    string ProjectId,
    string Name,
    IReadOnlyList<string> Scopes,
    ApiKeyTenants Tenants,
    bool ProjectDatabases,
    bool TenantTokens,
    string? TenantId = null,
    DateTimeOffset? ExpiresAt = null);

public sealed record CreatedApiKeyResponse(ApiKeyInfo Key, string Secret)
{
    private bool PrintMembers(StringBuilder builder) =>
        SdkRedaction.Print(builder, (nameof(Key), Key), (nameof(Secret), SdkRedaction.Secret(Secret)));
}

public sealed record CreateOAuthClientRequest(
    string Name,
    IReadOnlyList<string> RedirectUris,
    string? Scopes = null,
    bool IsPublic = true);

public sealed record OAuthClientInfo(
    string Id,
    string ProjectId,
    string ClientId,
    string Name,
    IReadOnlyList<string> RedirectUris,
    string Scopes,
    bool IsPublic,
    DateTimeOffset CreatedAt);

public sealed record CreatedOAuthClientResponse(OAuthClientInfo Client, string? ClientSecret)
{
    private bool PrintMembers(StringBuilder builder) =>
        SdkRedaction.Print(builder, (nameof(Client), Client), (nameof(ClientSecret), SdkRedaction.Secret(ClientSecret)));
}

public static class DatabaseConsistency
{
    public const string Eventual = "eventual";
    public const string Regional = "regional";
    public const string Strong = "strong";
}

public sealed record CreateDatabaseRequest(string Name)
{
    public IReadOnlyList<string>? Regions { get; init; }

    public string? Consistency { get; init; }
}

public sealed record UpdateDatabaseRequest(string Consistency);

public sealed record DatabaseInfo(string Id, string ProjectId, string Name, DateTimeOffset CreatedAt)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DatabaseFork? Fork { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TenantDatabaseBinding? Tenant { get; init; }

    public bool IsPlatform { get; init; }

    public IReadOnlyList<string> Regions { get; init; } = [];

    public string Consistency { get; init; } = DatabaseConsistency.Eventual;
}

public sealed record CreateBucketRequest(string Name);

public sealed record BucketInfo(string Id, string ProjectId, string Name, DateTimeOffset CreatedAt);

public sealed record ObjectInfo(
    string Id,
    string BucketId,
    string Key,
    string ContentType,
    long SizeBytes,
    string Sha256,
    DateTimeOffset UpdatedAt);

public sealed record DeletedResponse(string Id, bool Deleted = true);

internal sealed record ItemsResponse<T>(IReadOnlyList<T> Items, string? NextCursor = null, IReadOnlyList<string>? MissingRegions = null)
{
    public ItemPage<T> ToPage() => new(Items, NextCursor) { MissingRegions = MissingRegions ?? [] };
}
