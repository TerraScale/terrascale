using System.ComponentModel;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Audit;

public sealed record AuditLogEntry(
    string Id,
    string ProjectId,
    string ActorType,
    string ActorId,
    string ActorLabel,
    string Action,
    string TargetType,
    string TargetId,
    DateTimeOffset CreatedAt,
    IReadOnlyDictionary<string, string>? Metadata = null,
    string? IpAddress = null);

public sealed record AuditLogListResponse(IReadOnlyList<AuditLogEntry> Items, string? NextCursor = null);

public sealed record AuditLogQuery(
    [property: Description("Only return entries with this action, for example api_key.created.")] string? Action = null,
    [property: Description("Page size, 1-200 (default 50).")] int? Limit = null,
    [property: Description(CursorPagination.CursorDescription)] string? Cursor = null,
    [property: Description("Only return entries whose action starts with any of these comma-separated prefixes, for example auth_page.,oauth_client.,feature..")] string? ActionPrefix = null);

public readonly record struct AuditStoreReady(string Collection);

public readonly record struct AuditQueryInvalid(string Message);

public readonly union AuditStoreInitOutcome(AuditStoreReady, SystemStorageError);

public readonly union AuditPageOutcome(ItemPage<AuditLogEntry>, AuditQueryInvalid, SystemStorageError);

public static class AuditActors
{
    public const string User = "user";
    public const string ApiKey = "api_key";
    public const string System = "system";

    public static string KeyLabel(string name) => string.IsNullOrWhiteSpace(name) ? "API key" : name;
}

public static class AuditActions
{
    public const string UserPoolSaved = "user_pool.saved";
    public const string UserPoolDeleted = "user_pool.deleted";
    public const string UserPoolKeysRotated = "user_pool.keys_rotated";
    public const string ApiKeyCreated = "api_key.created";
    public const string ApiKeyRotated = "api_key.rotated";
    public const string ApiKeyRevoked = "api_key.revoked";
    public const string ApiKeyUpdated = "api_key.updated";
    public const string MemberInvited = "member.invited";
    public const string MemberJoined = "member.joined";
    public const string MemberRoleUpdated = "member.role_updated";
    public const string MemberRemoved = "member.removed";
    public const string InviteRevoked = "invite.revoked";
    public const string ProjectCreated = "project.created";
    public const string ProjectUpdated = "project.updated";
    public const string ProjectPlanSet = "project_plan.set";
    public const string ProjectPlanCleared = "project_plan.cleared";
    public const string FeatureSet = "feature.set";
    public const string FeatureDeleted = "feature.deleted";
    public const string AuthPageUpdated = "auth_page.updated";
    public const string AuthPageReset = "auth_page.reset";
    public const string AppDeployed = "app.deployed";
    public const string AppInvoked = "app.invoked";
    public const string AppRolledBack = "app.rolled_back";
    public const string AppDeleted = "app.deleted";
    public const string AppSecretSet = "app_secret.set";
    public const string AppSecretDeleted = "app_secret.deleted";
    public const string AppAlertUpdated = "app_alert.updated";
    public const string AppCachePurged = "app_cache.purged";
    public const string AssetBundleDeployed = "asset_bundle.deployed";
    public const string AssetBundleRolledBack = "asset_bundle.rolled_back";
    public const string AssetBundleDeleted = "asset_bundle.deleted";
    public const string AppAuthClientCreated = "app_auth_client.created";
    public const string AppAuthClientUpdated = "app_auth_client.updated";
    public const string AppAuthClientRotated = "app_auth_client.rotated";
    public const string AppAuthClientDeleted = "app_auth_client.deleted";
    public const string AppAuthKeyRotated = "app_auth_key.rotated";
    public const string AppUserDisabled = "app_user.disabled";
    public const string AppUserEnabled = "app_user.enabled";
    public const string AppUserSignedOut = "app_user.signed_out";
    public const string AppDomainCreated = "app_domain.created";
    public const string AppDomainUpdated = "app_domain.updated";
    public const string AppDomainVerified = "app_domain.verified";
    public const string AppDomainDeleted = "app_domain.deleted";
    public const string AppPinSet = "app_pin.set";
    public const string AppPinDeleted = "app_pin.deleted";
    public const string ContainerDeployRequested = "container.deploy_requested";
    public const string ContainerRollbackRequested = "container.rollback_requested";
    public const string DatabaseCreated = "database.created";
    public const string DatabaseDeleted = "database.deleted";
    public const string DatabaseEvicted = "database.evicted";
    public const string DatabaseHydrated = "database.hydrated";
    public const string BackupCreated = "backup.created";
    public const string BackupDownloaded = "backup.downloaded";
    public const string BackupRestored = "backup.restored";
    public const string BackupDeleted = "backup.deleted";
    public const string WebhookCreated = "webhook.created";
    public const string WebhookDeleted = "webhook.deleted";
    public const string WebhookSecretRotated = "webhook.secret_rotated";
    public const string WebhookUpdated = "webhook.updated";
    public const string WebhookDisabledOnVerification = "webhook.disabled_on_verification";
    public const string OAuthClientCreated = "oauth_client.created";
    public const string OAuthClientUpdated = "oauth_client.updated";
    public const string OAuthClientSecretRotated = "oauth_client.secret_rotated";
    public const string OAuthClientDeleted = "oauth_client.deleted";
    public const string BucketCreated = "bucket.created";
    public const string BucketDeleted = "bucket.deleted";
    public const string CollectionDescriptionSet = "collection.description_set";
    public const string CollectionCreated = "collection.created";
    public const string CollectionDeleted = "collection.deleted";
    public const string FieldAdded = "field.added";
    public const string RelationAdded = "relation.added";
    public const string RelationDropped = "relation.dropped";
    public const string IndexCreated = "index.created";
    public const string FieldDropped = "field.dropped";
    public const string IndexDropped = "index.dropped";
    public const string TenancyUpdated = "tenancy.updated";
    public const string SchemaPublished = "schema.published";
    public const string SchemaRollout = "schema.rollout";
    public const string TenantCreated = "tenant.created";
    public const string TenantRenamed = "tenant.renamed";
    public const string TenantDeleted = "tenant.deleted";
    public const string TenantDatabaseReserved = "tenant_database.reserved";
}

public static class AuditTargets
{
    public const string UserPool = "user_pool";
    public const string ApiKey = "api_key";
    public const string Member = "member";
    public const string Invite = "invite";
    public const string Project = "project";
    public const string Feature = "feature";
    public const string AuthPage = "auth_page";
    public const string App = "app";
    public const string AppSecret = "app_secret";
    public const string AppAlert = "app_alert";
    public const string AssetBundle = "asset_bundle";
    public const string AppDomain = "app_domain";
    public const string AppPin = "app_pin";
    public const string AppAuthClient = "app_auth_client";
    public const string AppAuthKey = "app_auth_key";
    public const string AppUser = "app_user";
    public const string Container = "container";
    public const string Database = "database";
    public const string Backup = "backup";
    public const string Webhook = "webhook";
    public const string OAuthClient = "oauth_client";
    public const string Bucket = "bucket";
    public const string Collection = "collection";
    public const string Field = "field";
    public const string Relation = "relation";
    public const string Index = "index";
    public const string Tenancy = "tenancy";
    public const string Tenant = "tenant";
    public const string SchemaTemplate = "schema_template";
}
