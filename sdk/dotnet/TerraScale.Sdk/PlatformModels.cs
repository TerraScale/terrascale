namespace TerraScale.Sdk;

public sealed record HealthResponse(string Status, string Region, string Node);

public sealed record RegionPeer(string Region, string Name, string Url, string Status);

public sealed record DiscoveryEndpoints(
    string Auth,
    string Projects,
    string Discovery,
    string Docs,
    string? Dashboard = null,
    string? OAuth = null,
    string? OidcConfiguration = null,
    string? Jwks = null,
    string? Billing = null,
    string? Regions = null,
    string? OpenApi = null);

public sealed record DiscoveryResponse(
    string Service,
    string Region,
    string Node,
    string PublicUrl,
    IReadOnlyList<RegionPeer> Regions,
    DiscoveryEndpoints Endpoints);

public sealed record RegisterRequest(string Email, string Password, string Name);

public sealed record LoginRequest(string Email, string Password);

public sealed record UserInfo(string Id, string Email, string Name, DateTimeOffset CreatedAt);

public sealed record AuthResponse(string Token, UserInfo User);

public sealed record LogoutResponse(bool SignedOut);

public sealed record CreateProjectRequest(string Name);

public sealed record ProjectInfo(string Id, string Name, string OwnerId, DateTimeOffset CreatedAt);

public sealed record CreateApiKeyRequest(string Name);

public sealed record ApiKeyInfo(string Id, string ProjectId, string Name, string Prefix, DateTimeOffset CreatedAt);

public sealed record CreatedApiKeyResponse(ApiKeyInfo Key, string Secret);

public sealed record CreateDatabaseRequest(string Name);

public sealed record DatabaseInfo(string Id, string ProjectId, string Name, DateTimeOffset CreatedAt);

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

internal sealed record ProjectListResponse(IReadOnlyList<ProjectInfo> Items);

internal sealed record ApiKeyListResponse(IReadOnlyList<ApiKeyInfo> Items);

internal sealed record DatabaseListResponse(IReadOnlyList<DatabaseInfo> Items);

internal sealed record BucketListResponse(IReadOnlyList<BucketInfo> Items);

internal sealed record ObjectListResponse(IReadOnlyList<ObjectInfo> Items);
