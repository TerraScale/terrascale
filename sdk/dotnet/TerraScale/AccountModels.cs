using System.Text;
using System.Text.Json.Serialization;

namespace TerraScale;

public sealed record ChangePasswordRequest(string CurrentPassword, string NewPassword)
{
    private bool PrintMembers(StringBuilder builder) =>
        SdkRedaction.Print(builder, (nameof(CurrentPassword), SdkRedaction.Secret(CurrentPassword)), (nameof(NewPassword), SdkRedaction.Secret(NewPassword)));
}

public sealed record PasswordChangedResponse(bool Changed, int RevokedSessions);

public sealed record UpdateProfileRequest(string Name);

public sealed record AccountSession(string Id, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, bool Current)
{
    public string? Browser { get; init; }

    public string? System { get; init; }

    public string? Country { get; init; }
}

public sealed record SessionsRevokedResponse(int Revoked);

public sealed record AccountDeletedResponse(string Id, int DeletedProjects, bool Deleted = true);

public sealed record AccountStepUp(string? Password = null, string? Code = null)
{
    private bool PrintMembers(StringBuilder builder) =>
        SdkRedaction.Print(builder, (nameof(Password), SdkRedaction.Secret(Password)), (nameof(Code), SdkRedaction.Secret(Code)));
}

public sealed record AccountStepUpRequirements(bool PasswordRequired, bool CodeRequired, bool SignInRequired, DateTimeOffset? RecentSignInUntil);

public static class SocialProviders
{
    public const string Google = "google";

    public const string GitHub = "github";
}

public sealed record UpdateOAuthClientRequest(string? Name = null, IReadOnlyList<string>? RedirectUris = null);

public static class OAuthGrantTypes
{
    public const string AuthorizationCode = "authorization_code";

    public const string RefreshToken = "refresh_token";
}

public static class OAuthTokenTypeHints
{
    public const string AccessToken = "access_token";

    public const string RefreshToken = "refresh_token";
}

internal sealed record OAuthTokenRequest(
    [property: JsonPropertyName("grant_type")] string GrantType,
    [property: JsonPropertyName("client_id")] string ClientId,
    [property: JsonPropertyName("client_secret")] string? ClientSecret = null,
    [property: JsonPropertyName("code")] string? Code = null,
    [property: JsonPropertyName("redirect_uri")] string? RedirectUri = null,
    [property: JsonPropertyName("code_verifier")] string? CodeVerifier = null,
    [property: JsonPropertyName("refresh_token")] string? RefreshToken = null,
    [property: JsonPropertyName("scope")] string? Scope = null);

internal sealed record OAuthRevokeRequest(
    [property: JsonPropertyName("token")] string Token,
    [property: JsonPropertyName("client_id")] string ClientId,
    [property: JsonPropertyName("client_secret")] string? ClientSecret = null,
    [property: JsonPropertyName("token_type_hint")] string? TokenTypeHint = null);

public sealed record OAuthTokenResponse(
    [property: JsonPropertyName("access_token")] string AccessToken,
    [property: JsonPropertyName("token_type")] string TokenType,
    [property: JsonPropertyName("expires_in")] long ExpiresIn,
    [property: JsonPropertyName("refresh_token")] string? RefreshToken,
    [property: JsonPropertyName("id_token")] string? IdToken,
    [property: JsonPropertyName("scope")] string Scope)
{
    private bool PrintMembers(StringBuilder builder) => SdkRedaction.Print(
        builder,
        (nameof(AccessToken), SdkRedaction.Secret(AccessToken)),
        (nameof(TokenType), TokenType),
        (nameof(ExpiresIn), ExpiresIn),
        (nameof(RefreshToken), SdkRedaction.Secret(RefreshToken)),
        (nameof(IdToken), SdkRedaction.Secret(IdToken)),
        (nameof(Scope), Scope));
}

public sealed record OAuthRevokeResponse(bool Revoked);

public sealed record OidcUserInfo(
    [property: JsonPropertyName("sub")] string Subject,
    [property: JsonPropertyName("email")] string? Email = null,
    [property: JsonPropertyName("email_verified")] bool? EmailVerified = null,
    [property: JsonPropertyName("name")] string? Name = null);

public static class ApiKeyScopes
{
    public const string Read = "read";

    public const string Write = "write";

    public const string Admin = "admin";

    public const string DbRead = "db:read";

    public const string DbWrite = "db:write";

    public const string DbAdmin = "db:admin";

    public const string BackupsManage = "backups:manage";

    public const string FnRead = "fn:read";

    public const string FnInvoke = "fn:invoke";

    public const string FnDeploy = "fn:deploy";

    public const string FnLogs = "fn:logs";

    public const string AppsRead = "apps:read";

    public const string AppsInvoke = "apps:invoke";

    public const string AppsDeploy = "apps:deploy";

    public const string AppsLogs = "apps:logs";

    public const string AppsSecrets = "apps:secrets";

    public const string AppsPreview = "apps:preview";

    public const string FunctionsRead = "functions:read";

    public const string FunctionsInvoke = "functions:invoke";

    public const string FunctionsDeploy = "functions:deploy";

    public const string FunctionsLogs = "functions:logs";

    public const string FunctionsSecrets = "functions:secrets";

    public const string FunctionsManage = "functions:manage";

    public const string FilesRead = "files:read";

    public const string FilesWrite = "files:write";

    public const string FilesAdmin = "files:admin";

    public const string LiveSubscribe = "live:subscribe";

    public const string WebhooksManage = "webhooks:manage";

    public const string TenancyManage = "tenancy:manage";

    public const string MetricsRead = "metrics:read";

    public const string AuditRead = "audit:read";

    public const string AuthUsersRead = "auth:users:read";

    public const string AuthUsersWrite = "auth:users:write";

    public const string AuthClientsManage = "auth:clients:manage";

    public const string AuthPoolsManage = "auth:pools:manage";

    public const string AuthSignIn = "auth:sign-in";
}

public sealed record UpdateProjectRequest(string Name);

public readonly record struct PageOptions(int? Limit = null, string? Cursor = null);

public sealed record ItemPage<T>(IReadOnlyList<T> Items, string? NextCursor)
{
    public IReadOnlyList<string> MissingRegions { get; init; } = [];

    [JsonIgnore]
    public bool HasMore => NextCursor is { Length: > 0 };
}

public sealed record DatabaseDetails(
    string Id,
    string ProjectId,
    string Name,
    DateTimeOffset CreatedAt,
    int CollectionCount,
    string Tier,
    bool Hot,
    long LocalBytes,
    long LastSeq,
    long MaxHlc,
    long RestoreEpoch)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DatabaseFork? Fork { get; init; }

    public IReadOnlyList<string> Regions { get; init; } = [];

    public string Consistency { get; init; } = DatabaseConsistency.Eventual;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TenantDatabaseBinding? Tenant { get; init; }
}
