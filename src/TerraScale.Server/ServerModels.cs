using System.ComponentModel;
using System.Text.Json;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;

namespace TerraScale.Server;

public sealed record ApiError(
    string Code,
    string Message,
    string? RequestId = null,
    [property: Description("In transactions: the operation that failed. Left out when no single operation is at fault.")] ApiErrorOperation? Operation = null,
    [property: Description("When a tenant cannot be deleted: names of the databases it still has, at most 100. Otherwise left out.")] IReadOnlyList<string>? Databases = null);

public sealed record ApiErrorOperation(
    [property: Description("Position in operations, from 0.")] int Index,
    string? Collection,
    string? Id);

public sealed record HealthResponse(string Status, string Region, string Node);

public sealed record DiscoveryResponse(
    string Service,
    string Region,
    string Node,
    string PublicUrl,
    IReadOnlyList<RegionPeer> Regions,
    DiscoveryEndpoints Endpoints);

public sealed record DiscoveryEndpoints(
    string Auth,
    string OAuth,
    string OidcConfiguration,
    string Jwks,
    string Projects,
    string Billing,
    string Discovery,
    string Regions,
    string Docs,
    string OpenApi);

public sealed record RegisterRequest(string Email, string Password, string Name);

public sealed record LoginRequest(string Email, string Password);

public sealed record UserInfo(string Id, string Email, string Name, DateTimeOffset CreatedAt, bool EmailVerified = false);

public sealed record AuthResponse(string Token, UserInfo User);

public sealed record LogoutResponse(bool SignedOut);

public sealed record CreateProjectRequest(string Name);

public sealed record ProjectInfo(string Id, string Name, string OwnerId, DateTimeOffset CreatedAt, string? Role = null)
{
    public bool IsPlatform { get; init; }

    public bool IsPersonal { get; init; }
}

public sealed record ProjectListResponse(IReadOnlyList<ProjectInfo> Items, string? NextCursor = null);

public sealed record CreateApiKeyRequest(
    string Name,
    IReadOnlyList<string>? Scopes = null,
    DateTimeOffset? ExpiresAt = null,
    ApiKeyTenantsRequest? Tenants = null,
    bool? ProjectDatabases = null);

public sealed record UpdateApiKeyRequest(
    IReadOnlyList<string>? Scopes = null,
    ApiKeyTenantsRequest? Tenants = null,
    bool? ProjectDatabases = null);

public sealed record ApiKeyInfo(
    string Id,
    string ProjectId,
    string Name,
    string Prefix,
    DateTimeOffset CreatedAt,
    IReadOnlyList<string>? Scopes = null,
    DateTimeOffset? ExpiresAt = null,
    DateTimeOffset? LastUsedAt = null)
{
    public ApiKeyTenantsInfo? Tenants { get; init; }

    public bool ProjectDatabases { get; init; } = true;

    public bool TenantTokens { get; init; }
}

public sealed record CreatedApiKeyResponse(ApiKeyInfo Key, string Secret);

public sealed record ApiKeyListResponse(IReadOnlyList<ApiKeyInfo> Items, string? NextCursor = null);

public sealed record CreateDatabaseRequest(string Name, IReadOnlyList<string>? Regions = null, string? Consistency = null);

public sealed record UpdateDatabaseRequest(string? Consistency = null);

public sealed record DatabaseFork(string Source, string? Label, string State, long DocumentsCopied, DateTimeOffset StartedAt, string? Error = null, long DocumentsTotal = 0)
{
    internal string? PreviewOwner { get; init; }
}

public sealed record ForkDatabaseRequest(string Data, string? Label = null);

public sealed record DatabaseInfo(string Id, string ProjectId, string Name, DateTimeOffset CreatedAt)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DatabaseFork? Fork { get; init; }
    internal string? ForkNode { get; init; }
    internal long ForkSequence { get; init; }
    internal long ForkHlc { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TenantDatabaseBinding? Tenant { get; init; }

    public bool IsPlatform { get; init; }

    public IReadOnlyList<string> Regions { get; init; } = [];

    public string Consistency { get; init; } = Features.Consistency.DatabaseConsistency.Eventual;

    [System.Text.Json.Serialization.JsonIgnore]
    public string? Use { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public long ConsistencyEpoch { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsUserPool { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsStrong => Consistency is Features.Consistency.DatabaseConsistency.Strong or Features.Consistency.DatabaseConsistency.Regional;

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsRegional => string.Equals(Consistency, Features.Consistency.DatabaseConsistency.Regional, StringComparison.Ordinal);
}

public sealed record DatabaseListResponse(IReadOnlyList<DatabaseInfo> Items, string? NextCursor = null);

public sealed record CollectionListResponse(IReadOnlyList<CollectionDefinition> Items);

public sealed record CreateBucketRequest(string Name);

public sealed record BucketInfo(string Id, string ProjectId, string Name, DateTimeOffset CreatedAt);

public sealed record BucketListResponse(IReadOnlyList<BucketInfo> Items, string? NextCursor = null);

public sealed record ObjectInfo(
    string Id,
    string BucketId,
    string Key,
    string ContentType,
    long SizeBytes,
    string Sha256,
    DateTimeOffset UpdatedAt);

public sealed record ObjectListResponse(
    IReadOnlyList<ObjectInfo> Items,
    string? NextCursor = null,
    IReadOnlyList<string>? CommonPrefixes = null);

public sealed record DeletedResponse(string Id, bool Deleted = true);

public sealed record DocumentEnvelope(JsonElement Data);

public readonly record struct AuthenticatedUser(string UserId, string Email, string Name)
{
    internal string SessionId { get; init; } = string.Empty;
}

[Flags]
public enum ApiKeyScopes : ulong
{
    None = 0,
    DbRead = 1UL << 0,
    DbWrite = 1UL << 1,
    DbAdmin = 1UL << 2,
    Backups = 1UL << 3,
    AppsRead = 1UL << 4,
    AppsInvoke = 1UL << 5,
    AppsDeploy = 1UL << 6,
    AppsLogs = 1UL << 7,
    FilesRead = 1UL << 8,
    FilesWrite = 1UL << 9,
    FilesAdmin = 1UL << 10,
    LiveRead = 1UL << 11,
    WebhooksManage = 1UL << 12,
    TenancyManage = 1UL << 13,
    MetricsRead = 1UL << 14,
    AuditRead = 1UL << 15,
    AuthUsersRead = 1UL << 16,
    AuthUsersWrite = 1UL << 17,
    AuthClientsManage = 1UL << 18,
    FunctionsRead = 1UL << 19,
    FunctionsInvoke = 1UL << 20,
    FunctionsDeploy = 1UL << 21,
    FunctionsLogs = 1UL << 22,
    FunctionsSecrets = 1UL << 23,
    FunctionsManage = 1UL << 24,
    AppsSecrets = 1UL << 25,
    AppsPreview = 1UL << 26,
    AuthPoolsManage = 1UL << 27,
    AuthSignIn = 1UL << 28,
    Functions = FunctionsRead | FunctionsInvoke | FunctionsDeploy | FunctionsLogs | FunctionsSecrets | FunctionsManage,
    FunctionsAdmin = FunctionsInvoke | FunctionsDeploy | FunctionsLogs | FunctionsSecrets | FunctionsManage,
    Read = DbRead | AppsRead | FilesRead | LiveRead | MetricsRead,
    Write = DbWrite | FilesWrite,
    Admin = DbAdmin | Backups | AppsInvoke | AppsDeploy | AppsLogs | FilesAdmin | WebhooksManage | TenancyManage | AuditRead
        | AuthUsersRead | AuthUsersWrite | AuthClientsManage | AuthPoolsManage | AuthSignIn,
    LegacyAll = Read | Write | Admin,
    All = LegacyAll | AppsSecrets | AppsPreview,
    ReadWithFunctions = Read | FunctionsRead,
    AdminWithFunctions = Admin | FunctionsAdmin,
    AllWithFunctions = All | Functions,
}

public readonly record struct AuthenticatedApiKey(string KeyId, string ProjectId, string Name, ApiKeyScopes Scopes, string? Prefix = null)
{
    public ApiKeyTenantAccess? Tenants { get; init; }

    public bool ProjectDatabases { get; init; } = true;

    public string? TokenTenantId { get; init; }

    public DateTimeOffset? TokenExpiresAt { get; init; }

    public ApiKeyTenantAccess TenantAccess => Tenants ?? ApiKeyTenantAccess.Derive(Scopes);

    public bool IsTenantToken => TokenTenantId is not null;

    public bool ReachesProjectDatabases => ProjectDatabases && TokenTenantId is null;

    public ApiKeyTenantAccess VisibleTenantAccess => TokenTenantId is { } tenantId
        ? new ApiKeyTenantAccess(TenantAccessMode.Selected, [tenantId], [], [], Derived: false)
        : TenantAccess;

    public bool IsTenantAdmin => (Scopes & ApiKeyScopes.TenancyManage) == ApiKeyScopes.TenancyManage && TenantAccess.IsAll && TokenTenantId is null;

    public bool Reaches(TenantInfo tenant) =>
        TenantAccess.Matches(tenant) && (TokenTenantId is null || string.Equals(TokenTenantId, tenant.Id, StringComparison.Ordinal));
}

public readonly record struct UnauthorizedCaller(string Reason)
{
    public const string RevokedCode = "key_revoked";

    public string Code { get => field ?? "unauthorized"; init; }

    public int StatusCode { get => field == 0 ? StatusCodes.Status401Unauthorized : field; init; }
}

public readonly union CallerIdentity(AuthenticatedUser, AuthenticatedApiKey, UnauthorizedCaller);
