using TerraScale.Engine.Schema;

namespace TerraScale.Server;

public sealed record TenantFieldDefinition(string Name, string Type, bool Required = false);

public sealed record TenantDatabaseSpec(
    string Name,
    string Environment = "production",
    string Service = "app",
    string? Template = null,
    int? Version = null,
    IReadOnlyList<string>? Regions = null);

public sealed record TenantTypeDefinition(
    string Key,
    string Label,
    IReadOnlyList<TenantFieldDefinition>? Fields = null,
    IReadOnlyList<TenantDatabaseSpec>? Databases = null);

public sealed record TenancySettings(bool PersonalDatabases, IReadOnlyList<TenantTypeDefinition> Types);

public sealed record EnsureTenantRequest(
    string Type,
    string ExternalId,
    string DisplayName,
    IReadOnlyDictionary<string, string>? Attributes = null);

public sealed record TenantInfo(
    string Id,
    string ProjectId,
    string Type,
    string ExternalId,
    string DisplayName,
    IReadOnlyDictionary<string, string> Attributes,
    DateTimeOffset CreatedAt);

public sealed record TenantListResponse(IReadOnlyList<TenantInfo> Items, string? NextCursor = null);

public sealed record TenantDatabaseBinding(
    string TenantId,
    string Name,
    string Environment,
    string Service,
    string? Template,
    int? Version,
    string State);

public sealed record TenantDirectoryQuery(string? Search = null, string? Type = null, int? Limit = null, string? Cursor = null);

public sealed record DatabaseDirectoryQuery(
    string? Search = null,
    string? TenantId = null,
    string? Environment = null,
    string? Service = null,
    int? Limit = null,
    string? Cursor = null);

public sealed record DatabaseDirectoryEntry(
    DatabaseInfo Database,
    long? Requests = null,
    long? Errors = null,
    long? StorageBytes = null,
    string? Tier = null);

public sealed record DatabaseDirectoryPage(
    IReadOnlyList<DatabaseDirectoryEntry> Items,
    string? NextCursor = null,
    long? Total = null);

public sealed record SchemaTemplateRequest(string Name, int Version, IReadOnlyList<CreateCollectionRequest> Collections);

public sealed record SchemaTemplateInfo(
    string Name,
    int Version,
    IReadOnlyList<CreateCollectionRequest> Collections,
    DateTimeOffset CreatedAt);

public sealed record SchemaTemplateList(IReadOnlyList<SchemaTemplateInfo> Items, string? NextCursor = null);

public sealed record SchemaRolloutRequest(
    string Template,
    int Version,
    IReadOnlyList<string> Databases,
    bool Preview = true);

public sealed record SchemaRolloutItem(
    string Database,
    string State,
    IReadOnlyList<string> Changes,
    string? Error = null);

public sealed record SchemaRolloutResult(IReadOnlyList<SchemaRolloutItem> Items);
