using System.ComponentModel;
using System.Text.Json.Serialization;
using TerraScale.Engine.Schema;

namespace TerraScale.Server;

public sealed record TenantFieldDefinition(string Name, string Type, bool Required = false);

public sealed record TenantDatabaseSpec(
    string Name,
    string Environment = "production",
    string Service = "app",
    string? Template = null,
    int? Version = null,
    IReadOnlyList<string>? Regions = null,
    [property: Description("How conflicting writes of this database are decided: 'eventual' (the default) or 'regional'. It is fixed when the database is created. 'regional' needs regions with at least two servers each.")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Consistency = null)
{
    [JsonIgnore]
    public bool IsRegional => Consistency is Features.Consistency.DatabaseConsistency.Regional;
}

public sealed record TenantTypeDefinition(
    string Key,
    string Label,
    IReadOnlyList<TenantFieldDefinition>? Fields = null,
    IReadOnlyList<TenantDatabaseSpec>? Databases = null);

public sealed record TenancySettings(bool PersonalDatabases, IReadOnlyList<TenantTypeDefinition> Types);

public sealed record EnsureTenantRequest(
    string Type,
    string ExternalId,
    string? DisplayName = null,
    IReadOnlyDictionary<string, string>? Attributes = null);

public sealed record TenantInfo(
    string Id,
    string ProjectId,
    string Type,
    string ExternalId,
    string DisplayName,
    IReadOnlyDictionary<string, string> Attributes,
    DateTimeOffset CreatedAt,
    long? DatabaseCount = null);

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
    string? Cursor = null,
    bool AcrossTenants = false,
    string? Template = null,
    int? Version = null,
    string? State = null,
    bool OnlyRevisions = false);

public sealed record DatabaseDirectoryEntry(
    DatabaseInfo Database,
    long? Requests = null,
    long? Errors = null,
    long? StorageBytes = null,
    string? Tier = null,
    string? TenantDisplayName = null,
    string? TenantType = null,
    string? StorageState = null,
    long? ServerErrors = null,
    string? Revision = null);

public sealed record DatabaseDirectoryPage(
    IReadOnlyList<DatabaseDirectoryEntry> Items,
    string? NextCursor = null,
    long? Total = null);

public sealed record SchemaTemplateRequest(string Name, int Version, IReadOnlyList<CreateCollectionRequest> Collections);

public sealed record SchemaTemplateInfo(
    string Name,
    int Version,
    IReadOnlyList<CreateCollectionRequest> Collections,
    DateTimeOffset CreatedAt,
    [property: Description("Only in the answer of publishing: what limits the use of this version. Absent when nothing does.")] string? Warning = null);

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
    string? Error = null,
    [property: Description("True when the server that answered has every collection, field, index and relation of this template version in this database. Another server can still be receiving them.")] bool Complete = false);

public sealed record SchemaRolloutResult(IReadOnlyList<SchemaRolloutItem> Items);

public sealed record DatabaseHandlesRequest(IReadOnlyList<string> Names);

public sealed record ProvisioningIssue(
    string Id,
    string TenantId,
    string DisplayName,
    string State,
    string Reason,
    int Attempts,
    DateTimeOffset NextAttemptAt);

public sealed record ProvisioningIssuePage(IReadOnlyList<ProvisioningIssue> Items, string? NextCursor = null);

public sealed record SchemaRolloutJobRequest(
    string Template,
    int Version,
    string? Environment = null,
    string? Service = null,
    string? Name = null,
    int? FromVersion = null,
    bool Preview = true);

public sealed record SchemaRolloutJob(
    string Id,
    SchemaRolloutJobRequest Selector,
    string State,
    long Processed,
    long Applied,
    long Pending,
    long Blocked,
    long Failed,
    DateTimeOffset CreatedAt,
    string? Message = null);

public sealed record SchemaRolloutJobPage(IReadOnlyList<SchemaRolloutJob> Items, string? NextCursor = null);
