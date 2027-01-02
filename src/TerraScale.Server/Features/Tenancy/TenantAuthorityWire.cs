using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Tenancy;

public static class TenantAuthorityKinds
{
    public const string Schema = "schema";
    public const string Settings = "settings";
    public const string Tenant = "tenant";
    public const string Personal = "personal";
    public const string TenantDatabase = "tenant_database";
    public const string Database = "database";
    public const string TenantBucket = "tenant_bucket";
    public const string TenantDelete = "tenant_delete";
    public const string ConsistentSettings = "consistent_settings";
    public const string ConsistentTenantDatabase = "consistent_tenant_database";
    public const string ConsistentDatabase = "consistent_database";
}

public static class TenantAuthorityStatuses
{
    public const string Ok = "ok";
    public const string NotEnabled = "not_enabled";
    public const string Invalid = "invalid";
    public const string NotFound = "not_found";
    public const string Conflict = "conflict";
    public const string FeatureDisabled = "feature_disabled";
    public const string LimitExceeded = "limit_exceeded";
    public const string Storage = "storage";
    public const string Unavailable = "unavailable";
    public const string InvalidBucket = "invalid_bucket";
    public const string HasBuckets = "has_buckets";
    public const string HasDatabases = "has_databases";
}

public sealed record TenantAuthorityCommand(
    string Kind,
    string ProjectId,
    string AuthorityNode,
    string PreferredRegion,
    TenantAuditActor Actor,
    TenancySettings? Settings = null,
    EnsureTenantRequest? Tenant = null,
    string? TenantId = null,
    TenantDatabaseSpec? Database = null,
    string? DatabaseName = null,
    IReadOnlyList<string>? Regions = null,
    SchemaTemplateRequest? Schema = null)
{
    public string? BucketName { get; init; }

    public long? SystemSinceSeq { get; init; }

    public string? Consistency { get; init; }

    public bool KnowsLaterTenantIds { get; init; }
}

public sealed record TenantAuthorityLimit(string Resource, string PlanSlug, long Limit, long Used)
{
    public bool AssignedPlan { get; init; }

    public bool PlatformOwned { get; init; }
}

public sealed record TenantAuthorityReply(
    string Status,
    string? Message = null,
    string? Code = null,
    bool Retryable = false,
    TenancySettings? Settings = null,
    TenantInfo? Tenant = null,
    IReadOnlyList<DatabaseInfo>? Databases = null,
    TenantAuthorityLimit? Limit = null,
    SchemaTemplateInfo? Schema = null)
{
    public CausalBookmark? FileBookmark { get; init; }

    public BucketInfo? Bucket { get; init; }

    public TenantDatabaseNames? Remaining { get; init; }

    public IReadOnlyList<OpLogEntry>? SystemOps { get; init; }

    public bool? SystemHasMore { get; init; }

    public long? SystemRestoreEpoch { get; init; }
}

public readonly union TenancyUpdateRoutedOutcome(
    TenancySettings,
    SystemValidation,
    SystemConflict,
    SystemStorageError,
    TenancyAuthorityUnavailable);

public readonly union TenantDatabaseRoutedOutcome(
    DatabaseInfo,
    SystemValidation,
    SystemNotFound,
    SystemConflict,
    TenancyFeatureDisabled,
    PlanLimitExceeded,
    SystemStorageError,
    TenancyAuthorityUnavailable);

public readonly union TenantEnsureRoutedOutcome(
    TenantProvisioned,
    TenancyNotEnabled,
    SystemValidation,
    SystemConflict,
    TenancyFeatureDisabled,
    PlanLimitExceeded,
    SystemStorageError,
    TenancyAuthorityUnavailable);

public readonly union CoordinatedDatabaseOutcome(
    DatabaseInfo,
    SystemValidation,
    SystemConflict,
    TenancyFeatureDisabled,
    PlanLimitExceeded,
    SystemStorageError,
    TenancyAuthorityUnavailable);

public static class TenantAuthorityReplies
{
    public static TenantAuthorityReply From(TenancyUpdateRoutedOutcome outcome) =>
        outcome switch
        {
            TenancySettings settings => new TenantAuthorityReply(TenantAuthorityStatuses.Ok, Settings: settings),
            SystemValidation invalid => Invalid(invalid),
            SystemConflict conflict => Conflict(conflict),
            SystemStorageError error => Storage(error),
            TenancyAuthorityUnavailable unavailable => Unavailable(unavailable),
        };

    public static TenantAuthorityReply From(TenantEnsureRoutedOutcome outcome) =>
        outcome switch
        {
            TenantProvisioned provisioned => new TenantAuthorityReply(
                TenantAuthorityStatuses.Ok,
                Tenant: provisioned.Tenant,
                Databases: provisioned.Databases),
            TenancyNotEnabled notEnabled => new TenantAuthorityReply(TenantAuthorityStatuses.NotEnabled, notEnabled.Message),
            SystemValidation invalid => Invalid(invalid),
            SystemConflict conflict => Conflict(conflict),
            TenancyFeatureDisabled => new TenantAuthorityReply(TenantAuthorityStatuses.FeatureDisabled),
            PlanLimitExceeded exceeded => Limit(exceeded),
            SystemStorageError error => Storage(error),
            TenancyAuthorityUnavailable unavailable => Unavailable(unavailable),
        };

    public static TenantAuthorityReply From(TenantDatabaseRoutedOutcome outcome) =>
        outcome switch
        {
            DatabaseInfo database => new TenantAuthorityReply(TenantAuthorityStatuses.Ok, Databases: [database]),
            SystemValidation invalid => Invalid(invalid),
            SystemNotFound notFound => new TenantAuthorityReply(TenantAuthorityStatuses.NotFound, notFound.Message),
            SystemConflict conflict => Conflict(conflict),
            TenancyFeatureDisabled => new TenantAuthorityReply(TenantAuthorityStatuses.FeatureDisabled),
            PlanLimitExceeded exceeded => Limit(exceeded),
            SystemStorageError error => Storage(error),
            TenancyAuthorityUnavailable unavailable => Unavailable(unavailable),
        };

    public static TenantAuthorityReply From(CoordinatedDatabaseOutcome outcome) =>
        outcome switch
        {
            DatabaseInfo database => new TenantAuthorityReply(TenantAuthorityStatuses.Ok, Databases: [database]),
            SystemValidation invalid => Invalid(invalid),
            SystemConflict conflict => Conflict(conflict),
            TenancyFeatureDisabled => new TenantAuthorityReply(TenantAuthorityStatuses.FeatureDisabled),
            PlanLimitExceeded exceeded => Limit(exceeded),
            SystemStorageError error => Storage(error),
            TenancyAuthorityUnavailable unavailable => Unavailable(unavailable),
        };

    public static TenantAuthorityReply From(TenantBucketOutcome outcome) =>
        outcome switch
        {
            BucketInfo bucket => new TenantAuthorityReply(TenantAuthorityStatuses.Ok) { Bucket = bucket },
            SystemValidation invalid => new TenantAuthorityReply(TenantAuthorityStatuses.InvalidBucket, invalid.Message),
            SystemNotFound missing => new TenantAuthorityReply(TenantAuthorityStatuses.NotFound, missing.Message),
            SystemConflict conflict => Conflict(conflict),
            PlanLimitExceeded exceeded => Limit(exceeded),
            SystemStorageError error => Storage(error),
            TenancyAuthorityUnavailable unavailable => Unavailable(unavailable),
        };

    public static TenantBucketOutcome ToBucket(TenantAuthorityReply reply) =>
        reply.Status switch
        {
            TenantAuthorityStatuses.Ok when reply.Bucket is { } bucket => bucket,
            TenantAuthorityStatuses.Invalid => TenantAuthority.Syncing(),
            TenantAuthorityStatuses.InvalidBucket => new SystemValidation(Text(reply)),
            TenantAuthorityStatuses.NotFound => new SystemNotFound(Text(reply)),
            TenantAuthorityStatuses.Conflict => ToConflict(reply),
            TenantAuthorityStatuses.LimitExceeded when reply.Limit is { } limit => ToLimit(limit),
            TenantAuthorityStatuses.Storage => new SystemStorageError(Text(reply)),
            TenantAuthorityStatuses.Unavailable => ToUnavailable(reply),
            var unexpected => Malformed(unexpected),
        };

    public static TenantAuthorityReply From(TenantRemovalOutcome outcome) =>
        outcome switch
        {
            TenantRemoved => new TenantAuthorityReply(TenantAuthorityStatuses.Ok),
            TenantHasBuckets => new TenantAuthorityReply(TenantAuthorityStatuses.HasBuckets),
            TenantDatabaseNames remaining => new TenantAuthorityReply(TenantAuthorityStatuses.HasDatabases) { Remaining = remaining },
            SystemNotFound notFound => new TenantAuthorityReply(TenantAuthorityStatuses.NotFound, notFound.Message),
            SystemStorageError error => Storage(error),
            TenancyAuthorityUnavailable unavailable => Unavailable(unavailable),
        };

    public static TenantRemovalOutcome ToRemoval(TenantAuthorityReply reply, string tenantId) =>
        reply.Status switch
        {
            TenantAuthorityStatuses.Ok => new TenantRemoved(tenantId),
            TenantAuthorityStatuses.HasBuckets => new TenantHasBuckets(),
            TenantAuthorityStatuses.HasDatabases when reply.Remaining is { } remaining => remaining,
            TenantAuthorityStatuses.NotFound => new SystemNotFound(Text(reply)),
            TenantAuthorityStatuses.Storage => new SystemStorageError(Text(reply)),
            TenantAuthorityStatuses.Unavailable => ToUnavailable(reply),
            TenantAuthorityStatuses.Invalid => TenantAuthority.Updating(),
            var unexpected => Malformed(unexpected),
        };

    public static TenantAuthorityReply Unavailable(TenancyAuthorityUnavailable unavailable) =>
        new(TenantAuthorityStatuses.Unavailable, unavailable.Message, unavailable.Code, unavailable.Retryable);

    public static TenantAuthorityReply Storage(SystemStorageError error) =>
        new(TenantAuthorityStatuses.Storage, error.Message);

    public static TenancyUpdateRoutedOutcome ToUpdate(TenantAuthorityReply reply) =>
        reply.Status switch
        {
            TenantAuthorityStatuses.Ok when reply.Settings is { } settings => settings,
            TenantAuthorityStatuses.Invalid => new SystemValidation(Text(reply)),
            TenantAuthorityStatuses.Conflict => ToConflict(reply),
            TenantAuthorityStatuses.Storage => new SystemStorageError(Text(reply)),
            TenantAuthorityStatuses.Unavailable => ToUnavailable(reply),
            var unexpected => Malformed(unexpected),
        };

    public static TenantEnsureRoutedOutcome ToEnsure(TenantAuthorityReply reply) =>
        reply.Status switch
        {
            TenantAuthorityStatuses.Ok when reply.Tenant is { } tenant => new TenantProvisioned(tenant, reply.Databases ?? []),
            TenantAuthorityStatuses.NotEnabled => new TenancyNotEnabled(Text(reply)),
            TenantAuthorityStatuses.Invalid => new SystemValidation(Text(reply)),
            TenantAuthorityStatuses.Conflict => ToConflict(reply),
            TenantAuthorityStatuses.FeatureDisabled => new TenancyFeatureDisabled(),
            TenantAuthorityStatuses.LimitExceeded when reply.Limit is { } limit => ToLimit(limit),
            TenantAuthorityStatuses.Storage => new SystemStorageError(Text(reply)),
            TenantAuthorityStatuses.Unavailable => ToUnavailable(reply),
            var unexpected => Malformed(unexpected),
        };

    public static TenantDatabaseRoutedOutcome ToTenantDatabase(TenantAuthorityReply reply) =>
        reply.Status switch
        {
            TenantAuthorityStatuses.Ok when reply.Databases is [var database] => database,
            TenantAuthorityStatuses.Invalid => new SystemValidation(Text(reply)),
            TenantAuthorityStatuses.NotFound => new SystemNotFound(Text(reply)),
            TenantAuthorityStatuses.Conflict => ToConflict(reply),
            TenantAuthorityStatuses.FeatureDisabled => new TenancyFeatureDisabled(),
            TenantAuthorityStatuses.LimitExceeded when reply.Limit is { } limit => ToLimit(limit),
            TenantAuthorityStatuses.Storage => new SystemStorageError(Text(reply)),
            TenantAuthorityStatuses.Unavailable => ToUnavailable(reply),
            var unexpected => Malformed(unexpected),
        };

    public static CoordinatedDatabaseOutcome ToDatabase(TenantAuthorityReply reply) =>
        reply.Status switch
        {
            TenantAuthorityStatuses.Ok when reply.Databases is [var database] => database,
            TenantAuthorityStatuses.Invalid => new SystemValidation(Text(reply)),
            TenantAuthorityStatuses.Conflict => ToConflict(reply),
            TenantAuthorityStatuses.FeatureDisabled => new TenancyFeatureDisabled(),
            TenantAuthorityStatuses.LimitExceeded when reply.Limit is { } limit => ToLimit(limit),
            TenantAuthorityStatuses.Storage => new SystemStorageError(Text(reply)),
            TenantAuthorityStatuses.Unavailable => ToUnavailable(reply),
            var unexpected => Malformed(unexpected),
        };

    public static TenancyUpdateOutcome ToPublic(TenancyUpdateRoutedOutcome outcome) =>
        outcome switch
        {
            TenancySettings settings => settings,
            SystemValidation invalid => invalid,
            SystemConflict conflict => conflict,
            SystemStorageError error => error,
            TenancyAuthorityUnavailable unavailable => Deferred(unavailable),
        };

    public static TenantDatabaseOutcome ToPublic(TenantDatabaseRoutedOutcome outcome) =>
        outcome switch
        {
            DatabaseInfo database => database,
            SystemValidation invalid => invalid,
            SystemNotFound notFound => notFound,
            SystemConflict conflict => conflict,
            TenancyFeatureDisabled disabled => disabled,
            PlanLimitExceeded exceeded => exceeded,
            SystemStorageError error => error,
            TenancyAuthorityUnavailable unavailable => Deferred(unavailable),
        };

    public static TenantEnsureOutcome ToPublic(TenantEnsureRoutedOutcome outcome) =>
        outcome switch
        {
            TenantProvisioned provisioned => provisioned,
            TenancyNotEnabled notEnabled => notEnabled,
            SystemValidation invalid => invalid,
            SystemConflict conflict => conflict,
            TenancyFeatureDisabled disabled => disabled,
            PlanLimitExceeded exceeded => exceeded,
            SystemStorageError error => error,
            TenancyAuthorityUnavailable unavailable => Deferred(unavailable),
        };

    private static SystemStorageError Deferred(TenancyAuthorityUnavailable unavailable) =>
        new($"{unavailable.Code}: {unavailable.Message}");

    private static TenantAuthorityReply Invalid(SystemValidation invalid) => new(TenantAuthorityStatuses.Invalid, invalid.Message);

    private static TenantAuthorityReply Conflict(SystemConflict conflict) => new(TenantAuthorityStatuses.Conflict, conflict.Message, conflict.Code);

    private static TenantAuthorityReply Limit(PlanLimitExceeded exceeded) =>
        new(
            TenantAuthorityStatuses.LimitExceeded,
            Limit: new TenantAuthorityLimit(exceeded.Resource, exceeded.PlanSlug, exceeded.Limit, exceeded.Used)
            {
                AssignedPlan = exceeded.AssignedPlan,
                PlatformOwned = exceeded.PlatformOwned,
            });

    private static PlanLimitExceeded ToLimit(TenantAuthorityLimit limit) =>
        new(limit.Resource, limit.PlanSlug, limit.Limit, limit.Used)
        {
            AssignedPlan = limit.AssignedPlan,
            PlatformOwned = limit.PlatformOwned,
        };

    private static TenancyAuthorityUnavailable ToUnavailable(TenantAuthorityReply reply) =>
        reply.Code is { Length: > 0 } code
            ? new TenancyAuthorityUnavailable(code, Text(reply), reply.Retryable)
            : TenantAuthority.Unreachable();

    private static TenancyAuthorityUnavailable Malformed(string? status) =>
        new(
            TenantAuthority.UnreachableCode,
            $"Tenant provisioning returned an unexpected answer ({status}). Retry the same request in a few seconds; retries never reserve twice.",
            Retryable: true);

    private static SystemConflict ToConflict(TenantAuthorityReply reply) =>
        new(Text(reply), reply.Code is { Length: > 0 } code ? code : SystemConflict.GeneralCode);

    private static string Text(TenantAuthorityReply reply) => reply.Message ?? string.Empty;
}
