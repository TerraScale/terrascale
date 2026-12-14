using System.Text.Json;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;

namespace TerraScale.Server;

public sealed record ApiError(string Code, string Message, string? RequestId = null);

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

public sealed record CreateApiKeyRequest(string Name, IReadOnlyList<string>? Scopes = null, DateTimeOffset? ExpiresAt = null);

public sealed record ApiKeyInfo(
    string Id,
    string ProjectId,
    string Name,
    string Prefix,
    DateTimeOffset CreatedAt,
    IReadOnlyList<string>? Scopes = null,
    DateTimeOffset? ExpiresAt = null,
    DateTimeOffset? LastUsedAt = null);

public sealed record CreatedApiKeyResponse(ApiKeyInfo Key, string Secret);

public sealed record ApiKeyListResponse(IReadOnlyList<ApiKeyInfo> Items, string? NextCursor = null);

public sealed record CreateDatabaseRequest(string Name, IReadOnlyList<string>? Regions = null);

public sealed record DatabaseInfo(string Id, string ProjectId, string Name, DateTimeOffset CreatedAt)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TenantDatabaseBinding? Tenant { get; init; }

    public bool IsPlatform { get; init; }

    public IReadOnlyList<string> Regions { get; init; } = [];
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
public enum ApiKeyScopes
{
    None = 0,
    Read = 1,
    Write = 2,
    Admin = 4,
    All = Read | Write | Admin,
}

public readonly record struct AuthenticatedApiKey(string KeyId, string ProjectId, string Name, ApiKeyScopes Scopes, string? Prefix = null);

public readonly record struct UnauthorizedCaller(string Reason);

public readonly union CallerIdentity(AuthenticatedUser, AuthenticatedApiKey, UnauthorizedCaller);
