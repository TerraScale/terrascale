using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Routing;
using TerraScale.Server.Features.Projects.Members;

namespace TerraScale.Server;

public readonly record struct ProjectAccessRule(
    string Method, string Route, ProjectRole MinimumRole, ApiKeyScopes KeyScope, ApiKeyScopes Alternatives = ApiKeyScopes.None)
{
    public bool SessionOnly => KeyScope == ApiKeyScopes.None;

    public bool Allows(ApiKeyScopes granted) =>
        (granted & KeyScope) == KeyScope || (granted & Alternatives) != ApiKeyScopes.None;
}

public static class ProjectAccessPolicy
{
    public const string ProjectPrefix = "/projects/{projectId}";

    private const string Get = "GET";
    private const string Head = "HEAD";
    private const string Post = "POST";
    private const string Put = "PUT";
    private const string Patch = "PATCH";
    private const string Delete = "DELETE";
    private const string Database = "/databases/{database}";
    private const string Collection = Database + "/collections/{collection}";
    private const string QueueRoute = Database + "/queues/{queue}";
    private const string TopicRoute = Database + "/topics/{topic}";
    private const string Backups = Database + "/backups";
    private const string Webhook = "/webhooks/{webhookId}";
    private const string Bucket = "/buckets/{bucket}";
    private const string App = "/apps/{app}";
    private const string AssetBundle = "/asset-bundles/{bundle}";
    private const string UserPool = "/user-pools/{pool}";
    private const string PoolUser = UserPool + "/users/{userId}";
    private const string Function = "/functions/{function}";
    private const string Handler = Function + "/handlers/{handler}";
    private const string FunctionEnvironment = Function + "/environments/{environment}";

    private const ProjectRole Viewer = ProjectRole.Viewer;
    private const ProjectRole Member = ProjectRole.Member;
    private const ProjectRole Admin = ProjectRole.Admin;
    private const ProjectRole Owner = ProjectRole.Owner;
    private const ApiKeyScopes SessionOnly = ApiKeyScopes.None;

    private static readonly ProjectAccessRule Unlisted = new(string.Empty, string.Empty, Owner, ApiKeyScopes.All);

    private const string TenantPrefix = "/tenants/{tenantId}";

    private static readonly ProjectAccessRule[] FileRules =
    [
        new(Get, "/buckets", Viewer, ApiKeyScopes.FilesRead),
        new(Post, "/buckets", Member, ApiKeyScopes.FilesAdmin),
        new(Delete, Bucket, Member, ApiKeyScopes.FilesAdmin),
        new(Get, Bucket + "/objects", Viewer, ApiKeyScopes.FilesRead),
        new(Get, Bucket + "/objects/{*key}", Viewer, ApiKeyScopes.FilesRead),
        new(Head, Bucket + "/objects/{*key}", Viewer, ApiKeyScopes.FilesRead),
        new(Put, Bucket + "/objects/{*key}", Member, ApiKeyScopes.FilesWrite),
        new(Delete, Bucket + "/objects/{*key}", Member, ApiKeyScopes.FilesWrite),
        new(Post, Bucket + "/links", Member, ApiKeyScopes.FilesRead, ApiKeyScopes.FilesWrite),
        new(Post, Bucket + "/copy", Member, ApiKeyScopes.FilesRead | ApiKeyScopes.FilesWrite),
    ];

    public static IReadOnlyList<ProjectAccessRule> Table { get; } =
    [
        new(Get, "", Viewer, ApiKeyScopes.MetricsRead),
        new(Patch, "", Owner, SessionOnly),
        new(Delete, "", Owner, SessionOnly),
        new(Get, "/audit", Admin, ApiKeyScopes.AuditRead),
        new(Get, "/analytics", Viewer, ApiKeyScopes.MetricsRead),
        new(Get, "/queues", Viewer, ApiKeyScopes.DbRead),
        new(Get, "/queue-metrics", Viewer, ApiKeyScopes.DbRead),
        new(Get, "/metrics/summary", Viewer, ApiKeyScopes.MetricsRead),
        new(Get, "/usage", Viewer, ApiKeyScopes.MetricsRead),
        new(Get, "/events", Viewer, ApiKeyScopes.LiveRead),
        new(Get, "/auth/features", Admin, SessionOnly),
        new(Get, "/auth/features/{key}", Viewer, ApiKeyScopes.MetricsRead),
        new(Put, "/auth/features/{key}", Admin, SessionOnly),
        new(Delete, "/auth/features/{key}", Admin, SessionOnly),
        new(Get, "/auth/page", Viewer, ApiKeyScopes.MetricsRead),
        new(Put, "/auth/page", Admin, SessionOnly),
        new(Delete, "/auth/page", Admin, SessionOnly),
        new(Get, "/keys", Admin, SessionOnly),
        new(Post, "/keys", Admin, SessionOnly),
        new(Delete, "/keys/{keyId}", Admin, SessionOnly),
        new(Patch, "/keys/{keyId}", Admin, SessionOnly),
        new(Get, "/keys/{keyId}/tenants", Admin, SessionOnly),
        new(Post, "/keys/{keyId}/rotate", Admin, SessionOnly),
        new(Get, "/oauth/clients", Admin, SessionOnly),
        new(Post, "/oauth/clients", Admin, SessionOnly),
        new(Patch, "/oauth/clients/{clientId}", Admin, SessionOnly),
        new(Delete, "/oauth/clients/{clientId}", Admin, SessionOnly),
        new(Post, "/oauth/clients/{clientId}/rotate-secret", Admin, SessionOnly),
        new(Get, "/github/trusts", Admin, SessionOnly),
        new(Post, "/github/trusts", Admin, SessionOnly),
        new(Delete, "/github/trusts/{id}", Admin, SessionOnly),
        new(Get, "/members", Viewer, SessionOnly),
        new(Post, "/members/invite", Admin, SessionOnly),
        new(Patch, "/members/{userId}", Admin, SessionOnly),
        new(Delete, "/members/{userId}", Viewer, SessionOnly),
        new(Get, "/members/{userId}/removal-preview", Viewer, SessionOnly),
        new(Delete, "/invites/{inviteId}", Admin, SessionOnly),
        new(Get, "/apps", Viewer, ApiKeyScopes.AppsRead),
        new(Get, "/apps/registry", Viewer, ApiKeyScopes.AppsRead),
        new(Get, "/apps/metrics", Viewer, ApiKeyScopes.AppsRead, ApiKeyScopes.MetricsRead),
        new(Get, "/apps/suspensions", Viewer, ApiKeyScopes.AppsRead),
        new(Get, App + "/payments", Owner, SessionOnly),
        new(Post, App + "/payments/{reference}/retry", Owner, SessionOnly),
        new(Get, App + "/users/{userId}/tenant", Admin, ApiKeyScopes.TenancyManage),
        new(Get, App + "/users/{userId}/database", Admin, ApiKeyScopes.TenancyManage),
        new(Get, App, Viewer, ApiKeyScopes.AppsRead),
        new(Post, App + "/blobs/missing", Admin, ApiKeyScopes.AppsDeploy, ApiKeyScopes.AppsPreview),
        new(Put, App + "/blobs/{sha256}", Admin, ApiKeyScopes.AppsDeploy, ApiKeyScopes.AppsPreview),
        new(Post, App + "/releases", Admin, ApiKeyScopes.AppsDeploy),
        new(Get, App + "/routes", Viewer, ApiKeyScopes.AppsRead),
        new(Get, App + "/triggers", Viewer, ApiKeyScopes.AppsRead),
        new(Post, App + "/crons/{cron}/run", Admin, ApiKeyScopes.AppsInvoke),
        new(Post, App + "/queues/{queue}/messages/{id}/retry", Admin, ApiKeyScopes.AppsInvoke),
        new(Get, App + "/queues/{queue}/dead", Viewer, ApiKeyScopes.AppsRead),
        new(Post, App + "/queues/{queue}/dead/retry", Admin, ApiKeyScopes.AppsInvoke),
        new(Post, App + "/queues/{queue}/dead/delete", Admin, ApiKeyScopes.AppsInvoke),
        new(Get, App + "/jobs", Viewer, ApiKeyScopes.AppsRead),
        new(Post, App + "/jobs/{id}/cancel", Admin, ApiKeyScopes.AppsInvoke),
        new(Get, App + "/assets", Viewer, ApiKeyScopes.AppsRead),
        new(Get, App + "/metrics", Viewer, ApiKeyScopes.AppsRead, ApiKeyScopes.MetricsRead),
        new(Get, App + "/custom-metrics", Viewer, ApiKeyScopes.AppsRead, ApiKeyScopes.MetricsRead),
        new(Get, App + "/analytics", Viewer, ApiKeyScopes.AppsRead, ApiKeyScopes.MetricsRead),
        new(Get, App + "/analytics/funnel", Viewer, ApiKeyScopes.AppsRead, ApiKeyScopes.MetricsRead),
        new(Get, App + "/traces", Viewer, ApiKeyScopes.AppsRead, ApiKeyScopes.MetricsRead),
        new(Get, App + "/traces/{traceId}", Viewer, ApiKeyScopes.AppsRead, ApiKeyScopes.MetricsRead),
        new(Get, App + "/releases/{version}/symbols", Viewer, ApiKeyScopes.AppsRead, ApiKeyScopes.MetricsRead),
        new(Put, App + "/releases/{version}/symbols", Admin, ApiKeyScopes.AppsDeploy),
        new(Delete, App + "/releases/{version}/symbols", Admin, ApiKeyScopes.AppsDeploy),
        new(Get, App + "/issues", Viewer, ApiKeyScopes.AppsRead, ApiKeyScopes.MetricsRead),
        new(Get, App + "/issues/{issueId}", Viewer, ApiKeyScopes.AppsRead, ApiKeyScopes.MetricsRead),
        new(Patch, App + "/issues/{issueId}", Admin, ApiKeyScopes.AppsDeploy),
        new(Post, App + "/issues/{issueId}/notes", Admin, ApiKeyScopes.AppsDeploy),
        new(Post, App + "/issues/bulk", Admin, ApiKeyScopes.AppsDeploy),
        new(Delete, App + "/issues/{issueId}", Admin, ApiKeyScopes.AppsDeploy),
        new(Get, App + "/error-alerts", Viewer, ApiKeyScopes.AppsRead, ApiKeyScopes.MetricsRead),
        new(Put, App + "/error-alerts", Admin, ApiKeyScopes.AppsDeploy),
        new(Get, App + "/alerts", Viewer, ApiKeyScopes.AppsRead, ApiKeyScopes.MetricsRead),
        new(Put, App + "/alerts", Admin, ApiKeyScopes.AppsDeploy),
        new(Post, App + "/cache/purge", Admin, ApiKeyScopes.AppsDeploy),
        new(Get, App + "/pins", Admin, ApiKeyScopes.AppsRead, ApiKeyScopes.AppsDeploy),
        new(Get, App + "/pins/{tenantId}", Admin, ApiKeyScopes.AppsRead, ApiKeyScopes.AppsDeploy),
        new(Put, App + "/pins/{tenantId}", Admin, ApiKeyScopes.AppsDeploy),
        new(Delete, App + "/pins/{tenantId}", Admin, ApiKeyScopes.AppsDeploy),
        new(Get, App + "/previews", Viewer, ApiKeyScopes.AppsRead, ApiKeyScopes.AppsDeploy | ApiKeyScopes.AppsPreview),
        new(Post, App + "/previews", Admin, ApiKeyScopes.AppsDeploy, ApiKeyScopes.AppsPreview),
        new(Post, App + "/previews/data", Admin, ApiKeyScopes.AppsPreview, ApiKeyScopes.AppsDeploy),
        new(Delete, App + "/previews/keys/{key}", Admin, ApiKeyScopes.AppsPreview, ApiKeyScopes.AppsDeploy),
        new(Post, App + "/requirements", Admin, ApiKeyScopes.AppsDeploy),
        new(Get, App + "/previews/{version}", Viewer, ApiKeyScopes.AppsRead, ApiKeyScopes.AppsDeploy | ApiKeyScopes.AppsPreview),
        new(Post, App + "/previews/{version}/promote", Admin, ApiKeyScopes.AppsDeploy),
        new(Delete, App + "/previews/{version}", Admin, ApiKeyScopes.AppsDeploy, ApiKeyScopes.AppsPreview),
        new(Get, App + "/rollout", Viewer, ApiKeyScopes.AppsRead),
        new(Post, App + "/rollout", Admin, ApiKeyScopes.AppsDeploy),
        new(Patch, App + "/rollout", Admin, ApiKeyScopes.AppsDeploy),
        new(Post, App + "/rollout/finish", Admin, ApiKeyScopes.AppsDeploy),
        new(Post, App + "/rollout/abort", Admin, ApiKeyScopes.AppsDeploy),
        new(Get, App + "/auto-rollback", Viewer, ApiKeyScopes.AppsRead),
        new(Put, App + "/auto-rollback", Admin, ApiKeyScopes.AppsDeploy),
        new(Delete, App + "/auto-rollback", Admin, ApiKeyScopes.AppsDeploy),
        new(Get, App + "/secrets", Admin, ApiKeyScopes.AppsSecrets),
        new(Get, App + "/secrets/{name}", Admin, ApiKeyScopes.AppsSecrets),
        new(Put, App + "/secrets/{name}", Admin, ApiKeyScopes.AppsSecrets),
        new(Delete, App + "/secrets/{name}", Admin, ApiKeyScopes.AppsSecrets),
        new(Get, App + "/preview-secrets", Admin, ApiKeyScopes.AppsSecrets),
        new(Get, App + "/preview-secrets/{name}", Admin, ApiKeyScopes.AppsSecrets),
        new(Put, App + "/preview-secrets/{name}", Admin, ApiKeyScopes.AppsSecrets),
        new(Delete, App + "/preview-secrets/{name}", Admin, ApiKeyScopes.AppsSecrets),
        new(Post, App + "/invoke", Admin, ApiKeyScopes.AppsInvoke),
        new(Get, App + "/logs", Admin, ApiKeyScopes.AppsLogs),
        new(Get, App + "/logs/stream", Admin, ApiKeyScopes.AppsLogs),
        new(Post, App + "/rollback", Admin, ApiKeyScopes.AppsDeploy),
        new(Delete, App, Admin, ApiKeyScopes.AppsDeploy),
        new(Get, "/asset-bundles", Viewer, ApiKeyScopes.AppsRead),
        new(Get, AssetBundle, Viewer, ApiKeyScopes.AppsRead),
        new(Get, AssetBundle + "/assets", Viewer, ApiKeyScopes.AppsRead),
        new(Post, AssetBundle + "/blobs/missing", Admin, ApiKeyScopes.AppsDeploy),
        new(Put, AssetBundle + "/blobs/{sha256}", Admin, ApiKeyScopes.AppsDeploy),
        new(Post, AssetBundle + "/versions", Admin, ApiKeyScopes.AppsDeploy),
        new(Post, AssetBundle + "/rollback", Admin, ApiKeyScopes.AppsDeploy),
        new(Delete, AssetBundle, Admin, ApiKeyScopes.AppsDeploy),
        new(Get, App + "/auth/clients", Admin, ApiKeyScopes.AuthClientsManage, ApiKeyScopes.AppsDeploy),
        new(Post, App + "/auth/clients", Admin, ApiKeyScopes.AuthClientsManage, ApiKeyScopes.AppsDeploy),
        new(Get, App + "/auth/clients/{clientId}", Admin, ApiKeyScopes.AuthClientsManage, ApiKeyScopes.AppsDeploy),
        new(Patch, App + "/auth/clients/{clientId}", Admin, ApiKeyScopes.AuthClientsManage, ApiKeyScopes.AppsDeploy),
        new(Delete, App + "/auth/clients/{clientId}", Admin, ApiKeyScopes.AuthClientsManage, ApiKeyScopes.AppsDeploy),
        new(Post, App + "/auth/clients/{clientId}/rotate-secret", Admin, ApiKeyScopes.AuthClientsManage, ApiKeyScopes.AppsDeploy),
        new(Get, App + "/auth/keys", Admin, ApiKeyScopes.AuthClientsManage, ApiKeyScopes.AppsDeploy),
        new(Post, App + "/auth/keys/rotate", Admin, ApiKeyScopes.AuthClientsManage, ApiKeyScopes.AppsDeploy),
        new(Get, App + "/users", Admin, ApiKeyScopes.AuthUsersRead, ApiKeyScopes.AuthUsersWrite | ApiKeyScopes.AppsDeploy),
        new(Get, App + "/users/{userId}", Admin, ApiKeyScopes.AuthUsersRead, ApiKeyScopes.AuthUsersWrite | ApiKeyScopes.AppsDeploy),
        new(Get, App + "/users/{userId}/sessions", Admin, ApiKeyScopes.AuthUsersRead, ApiKeyScopes.AuthUsersWrite | ApiKeyScopes.AppsDeploy),
        new(Get, App + "/users/{userId}/sessions/{sid}", Admin, ApiKeyScopes.AuthUsersRead, ApiKeyScopes.AuthUsersWrite | ApiKeyScopes.AppsDeploy),
        new(Post, App + "/users/{userId}/disable", Admin, ApiKeyScopes.AuthUsersWrite, ApiKeyScopes.AppsDeploy),
        new(Post, App + "/users/{userId}/enable", Admin, ApiKeyScopes.AuthUsersWrite, ApiKeyScopes.AppsDeploy),
        new(Post, App + "/users/{userId}/revoke-sessions", Admin, ApiKeyScopes.AuthUsersWrite, ApiKeyScopes.AppsDeploy),
        new(Get, "/user-pools", Admin, ApiKeyScopes.AuthPoolsManage, ApiKeyScopes.AuthUsersRead | ApiKeyScopes.AuthUsersWrite | ApiKeyScopes.AuthSignIn),
        new(Get, UserPool, Admin, ApiKeyScopes.AuthPoolsManage, ApiKeyScopes.AuthUsersRead | ApiKeyScopes.AuthUsersWrite | ApiKeyScopes.AuthSignIn),
        new(Put, UserPool, Admin, ApiKeyScopes.AuthPoolsManage),
        new(Delete, UserPool, Admin, ApiKeyScopes.AuthPoolsManage),
        new(Post, UserPool + "/keys/rotate", Admin, ApiKeyScopes.AuthPoolsManage),
        new(Get, UserPool + "/passkey-domains", Admin, ApiKeyScopes.AuthPoolsManage),
        new(Put, UserPool + "/passkey-domains/{rpId}", Admin, ApiKeyScopes.AuthPoolsManage),
        new(Delete, UserPool + "/passkey-domains/{rpId}", Admin, ApiKeyScopes.AuthPoolsManage),
        new(Get, UserPool + "/users", Admin, ApiKeyScopes.AuthUsersRead, ApiKeyScopes.AuthUsersWrite),
        new(Get, PoolUser, Admin, ApiKeyScopes.AuthUsersRead, ApiKeyScopes.AuthUsersWrite),
        new(Get, PoolUser + "/sessions", Admin, ApiKeyScopes.AuthUsersRead, ApiKeyScopes.AuthUsersWrite),
        new(Get, PoolUser + "/passkeys", Admin, ApiKeyScopes.AuthUsersRead, ApiKeyScopes.AuthUsersWrite),
        new(Get, PoolUser + "/tenants", Admin, ApiKeyScopes.AuthUsersRead, ApiKeyScopes.AuthUsersWrite),
        new(Get, UserPool + "/events", Admin, ApiKeyScopes.AuthUsersRead, ApiKeyScopes.AuthUsersWrite),
        new(Get, UserPool + "/export", Admin, ApiKeyScopes.AuthUsersRead, ApiKeyScopes.AuthUsersWrite),
        new(Get, UserPool + "/export/secrets", Admin, ApiKeyScopes.AuthPoolsManage | ApiKeyScopes.AuthUsersRead),
        new(Post, UserPool + "/users", Admin, ApiKeyScopes.AuthUsersWrite),
        new(Patch, PoolUser, Admin, ApiKeyScopes.AuthUsersWrite),
        new(Delete, PoolUser, Admin, ApiKeyScopes.AuthUsersWrite),
        new(Post, PoolUser + "/disable", Admin, ApiKeyScopes.AuthUsersWrite),
        new(Post, PoolUser + "/enable", Admin, ApiKeyScopes.AuthUsersWrite),
        new(Delete, PoolUser + "/sessions", Admin, ApiKeyScopes.AuthUsersWrite),
        new(Delete, UserPool + "/sessions/{sessionId}", Admin, ApiKeyScopes.AuthUsersWrite),
        new(Delete, PoolUser + "/totp", Admin, ApiKeyScopes.AuthUsersWrite),
        new(Delete, PoolUser + "/passkeys/{passkeyId}", Admin, ApiKeyScopes.AuthUsersWrite),
        new(Put, PoolUser + "/tenants/{tenantId}", Admin, ApiKeyScopes.AuthUsersWrite),
        new(Delete, PoolUser + "/tenants/{tenantId}", Admin, ApiKeyScopes.AuthUsersWrite),
        new(Post, UserPool + "/import", Admin, ApiKeyScopes.AuthUsersWrite),
        new(Get, UserPool + "/jwks", Admin, ApiKeyScopes.AuthSignIn, ApiKeyScopes.AuthUsersRead | ApiKeyScopes.AuthUsersWrite),
        new(Get, UserPool + "/revocations", Admin, ApiKeyScopes.AuthSignIn, ApiKeyScopes.AuthUsersRead | ApiKeyScopes.AuthUsersWrite),
        new(Post, UserPool + "/sessions/verify", Admin, ApiKeyScopes.AuthSignIn, ApiKeyScopes.AuthUsersRead | ApiKeyScopes.AuthUsersWrite),
        new(Post, UserPool + "/sign-up", Admin, ApiKeyScopes.AuthSignIn),
        new(Post, UserPool + "/sign-in", Admin, ApiKeyScopes.AuthSignIn),
        new(Post, UserPool + "/sign-in/mfa", Admin, ApiKeyScopes.AuthSignIn),
        new(Post, UserPool + "/sign-out", Admin, ApiKeyScopes.AuthSignIn),
        new(Post, UserPool + "/sessions/refresh", Admin, ApiKeyScopes.AuthSignIn),
        new(Post, UserPool + "/password/change", Admin, ApiKeyScopes.AuthSignIn),
        new(Post, UserPool + "/password/forgot", Admin, ApiKeyScopes.AuthSignIn),
        new(Post, UserPool + "/password/reset", Admin, ApiKeyScopes.AuthSignIn),
        new(Post, UserPool + "/email/verification", Admin, ApiKeyScopes.AuthSignIn),
        new(Post, UserPool + "/email/verify", Admin, ApiKeyScopes.AuthSignIn),
        new(Post, UserPool + "/email/sign-in/start", Admin, ApiKeyScopes.AuthSignIn),
        new(Post, UserPool + "/email/sign-in/finish", Admin, ApiKeyScopes.AuthSignIn),
        new(Post, UserPool + "/account/sessions", Admin, ApiKeyScopes.AuthSignIn),
        new(Post, UserPool + "/account/sessions/end", Admin, ApiKeyScopes.AuthSignIn),
        new(Post, UserPool + "/account/sign-out-everywhere", Admin, ApiKeyScopes.AuthSignIn),
        new(Post, UserPool + "/account/update", Admin, ApiKeyScopes.AuthSignIn),
        new(Post, UserPool + "/account/passkeys", Admin, ApiKeyScopes.AuthSignIn),
        new(Post, UserPool + "/account/passkeys/delete", Admin, ApiKeyScopes.AuthSignIn),
        new(Post, UserPool + "/account/export", Admin, ApiKeyScopes.AuthSignIn),
        new(Post, UserPool + "/totp/start", Admin, ApiKeyScopes.AuthSignIn),
        new(Post, UserPool + "/totp/confirm", Admin, ApiKeyScopes.AuthSignIn),
        new(Post, UserPool + "/totp/disable", Admin, ApiKeyScopes.AuthSignIn),
        new(Post, UserPool + "/totp/recovery-codes", Admin, ApiKeyScopes.AuthSignIn),
        new(Post, UserPool + "/passkeys/start", Admin, ApiKeyScopes.AuthSignIn),
        new(Post, UserPool + "/passkeys/finish", Admin, ApiKeyScopes.AuthSignIn),
        new(Post, UserPool + "/passkeys/sign-in/start", Admin, ApiKeyScopes.AuthSignIn),
        new(Post, UserPool + "/passkeys/sign-in/finish", Admin, ApiKeyScopes.AuthSignIn),
        new(Post, UserPool + "/social/{provider}/start", Admin, ApiKeyScopes.AuthSignIn),
        new(Post, UserPool + "/social/{provider}/finish", Admin, ApiKeyScopes.AuthSignIn),
        new(Get, "/functions", Viewer, ApiKeyScopes.FunctionsRead),
        new(Post, "/functions", Admin, ApiKeyScopes.FunctionsDeploy),
        new(Get, Function, Viewer, ApiKeyScopes.FunctionsRead),
        new(Patch, Function, Admin, ApiKeyScopes.FunctionsManage),
        new(Delete, Function, Admin, ApiKeyScopes.FunctionsManage),
        new(Post, Function + "/restore", Admin, ApiKeyScopes.FunctionsManage),
        new(Get, Function + "/versions", Viewer, ApiKeyScopes.FunctionsRead),
        new(Post, Function + "/versions", Admin, ApiKeyScopes.FunctionsDeploy),
        new(Get, Function + "/versions/{version}", Viewer, ApiKeyScopes.FunctionsRead),
        new(Delete, Function + "/versions/{version}", Admin, ApiKeyScopes.FunctionsManage),
        new(Get, Function + "/versions/{version}/source", Viewer, ApiKeyScopes.FunctionsRead),
        new(Get, FunctionEnvironment, Viewer, ApiKeyScopes.FunctionsRead),
        new(Post, FunctionEnvironment + "/activate", Admin, ApiKeyScopes.FunctionsDeploy),
        new(Patch, FunctionEnvironment, Admin, ApiKeyScopes.FunctionsDeploy),
        new(Post, Handler + "/call", Member, ApiKeyScopes.FunctionsInvoke),
        new(Post, Handler + "/test", Member, ApiKeyScopes.FunctionsInvoke),
        new(Get, Function + "/invocations", Member, ApiKeyScopes.FunctionsLogs),
        new(Get, Function + "/invocations/{invocation}", Member, ApiKeyScopes.FunctionsLogs),
        new(Get, Function + "/logs/stream", Member, ApiKeyScopes.FunctionsLogs),
        new(Get, Function + "/metrics", Viewer, ApiKeyScopes.FunctionsRead),
        new(Get, Function + "/issues", Member, ApiKeyScopes.FunctionsLogs),
        new(Get, "/function-environments", Viewer, ApiKeyScopes.FunctionsRead),
        new(Post, "/function-environments", Admin, ApiKeyScopes.FunctionsManage),
        new(Patch, "/function-environments/{environment}", Admin, ApiKeyScopes.FunctionsManage),
        new(Delete, "/function-environments/{environment}", Admin, ApiKeyScopes.FunctionsManage),
        new(Get, "/function-secrets", Admin, ApiKeyScopes.FunctionsSecrets),
        new(Put, "/function-secrets/{environment}/{name}", Admin, ApiKeyScopes.FunctionsSecrets),
        new(Delete, "/function-secrets/{environment}/{name}", Admin, ApiKeyScopes.FunctionsSecrets),
        new(Post, "/keys/{keyId}/functions-access", Admin, SessionOnly),
        new(Get, "/app-domains", Owner, SessionOnly),
        new(Post, "/app-domains", Owner, SessionOnly),
        new(Patch, "/app-domains/{id}", Owner, SessionOnly),
        new(Post, "/app-domains/{id}/verify", Owner, SessionOnly),
        new(Delete, "/app-domains/{id}", Owner, SessionOnly),
        new(Get, "/dashboard/database-capacity", Viewer, SessionOnly),
        new(Get, "/dashboard/views", Viewer, SessionOnly),
        new(Post, "/dashboard/views", Admin, SessionOnly),
        new(Put, "/dashboard/views/{viewId}", Admin, SessionOnly),
        new(Delete, "/dashboard/views/{viewId}", Admin, SessionOnly),
        new(Put, "/dashboard/default-view", Admin, SessionOnly),
        new(Delete, "/dashboard/default-view", Admin, SessionOnly),
        new(Get, "/dashboard/preferences", Viewer, SessionOnly),
        new(Put, "/dashboard/preferences/pins/{database}", Viewer, SessionOnly),
        new(Delete, "/dashboard/preferences/pins/{database}", Viewer, SessionOnly),
        new(Post, "/dashboard/preferences/recents", Viewer, SessionOnly),
        new(Delete, "/dashboard/preferences/recents", Viewer, SessionOnly),
        new(Put, "/dashboard/preferences/filter", Viewer, SessionOnly),
        new(Delete, "/dashboard/preferences/filter", Viewer, SessionOnly),
        new(Get, "/tenancy", Admin, ApiKeyScopes.TenancyManage),
        new(Put, "/tenancy", Admin, ApiKeyScopes.TenancyManage),
        new(Get, "/tenancy/issues", Admin, ApiKeyScopes.TenancyManage),
        new(Post, "/tenancy/issues/{issueId}/retry", Admin, ApiKeyScopes.TenancyManage),
        new(Post, "/database-directory/resolve", Admin, ApiKeyScopes.TenancyManage),
        new(Get, "/schema-rollout-jobs", Admin, ApiKeyScopes.TenancyManage),
        new(Post, "/schema-rollout-jobs", Admin, ApiKeyScopes.TenancyManage),
        new(Post, "/schema-rollout-jobs/{id}/{action}", Admin, ApiKeyScopes.TenancyManage),
        new(Post, "/tenant-tokens", Admin, ApiKeyScopes.DbRead, ApiKeyScopes.DbWrite | ApiKeyScopes.DbAdmin | ApiKeyScopes.LiveRead),
        new(Get, "/tenants", Admin, ApiKeyScopes.TenancyManage),
        new(Post, "/tenants", Admin, ApiKeyScopes.TenancyManage),
        new(Get, "/tenants/{tenantId}", Admin, ApiKeyScopes.TenancyManage),
        new(Delete, "/tenants/{tenantId}", Admin, ApiKeyScopes.TenancyManage),
        new(Post, "/tenants/{tenantId}/databases", Admin, ApiKeyScopes.TenancyManage),
        new(Get, "/database-directory", Viewer, ApiKeyScopes.DbRead),
        new(Get, "/schema-templates", Admin, ApiKeyScopes.TenancyManage),
        new(Get, "/schema-templates/{template}/{version}", Admin, ApiKeyScopes.TenancyManage),
        new(Post, "/schema-templates", Admin, ApiKeyScopes.TenancyManage),
        new(Post, "/schema-rollouts", Admin, ApiKeyScopes.TenancyManage),
        new(Get, "/databases", Viewer, ApiKeyScopes.DbRead),
        new(Post, "/databases", Member, ApiKeyScopes.DbAdmin),
        new(Post, Database + "/fork", Admin, ApiKeyScopes.DbAdmin | ApiKeyScopes.DbRead),
        new(Get, Database, Viewer, ApiKeyScopes.DbRead),
        new(Patch, Database, Admin, ApiKeyScopes.DbAdmin),
        new(Delete, Database, Admin, ApiKeyScopes.DbAdmin),
        new(Get, Database + "/queues", Viewer, ApiKeyScopes.DbRead),
        new(Post, Database + "/queues/import", Admin, ApiKeyScopes.DbAdmin),
        new(Get, QueueRoute, Viewer, ApiKeyScopes.DbRead),
        new(Patch, QueueRoute, Admin, ApiKeyScopes.DbAdmin),
        new(Delete, QueueRoute, Admin, ApiKeyScopes.DbAdmin),
        new(Post, QueueRoute + "/send", Member, ApiKeyScopes.DbWrite),
        new(Post, QueueRoute + "/batch", Member, ApiKeyScopes.DbWrite),
        new(Post, QueueRoute + "/receive", Member, ApiKeyScopes.DbWrite),
        new(Post, QueueRoute + "/ack", Member, ApiKeyScopes.DbWrite),
        new(Post, QueueRoute + "/ack/batch", Member, ApiKeyScopes.DbWrite),
        new(Post, QueueRoute + "/retry", Member, ApiKeyScopes.DbWrite),
        new(Post, QueueRoute + "/release", Member, ApiKeyScopes.DbWrite),
        new(Post, QueueRoute + "/extend", Member, ApiKeyScopes.DbWrite),
        new(Get, QueueRoute + "/messages", Viewer, ApiKeyScopes.DbRead),
        new(Get, QueueRoute + "/messages/{id}", Viewer, ApiKeyScopes.DbRead),
        new(Delete, QueueRoute + "/messages/{id}", Member, ApiKeyScopes.DbWrite),
        new(Get, Database + "/topics", Viewer, ApiKeyScopes.DbRead),
        new(Get, TopicRoute, Viewer, ApiKeyScopes.DbRead),
        new(Post, TopicRoute + "/publish", Member, ApiKeyScopes.DbWrite),
        new(Post, TopicRoute + "/batch", Member, ApiKeyScopes.DbWrite),
        new(Put, TopicRoute + "/queues/{queue}", Admin, ApiKeyScopes.DbAdmin),
        new(Delete, TopicRoute + "/queues/{queue}", Admin, ApiKeyScopes.DbAdmin),
        new(Get, QueueRoute + "/metrics", Viewer, ApiKeyScopes.DbRead),
        new(Get, QueueRoute + "/errors", Viewer, ApiKeyScopes.DbRead),
        new(Post, QueueRoute + "/replay", Admin, ApiKeyScopes.DbAdmin),
        new(Post, QueueRoute + "/purge", Admin, ApiKeyScopes.DbAdmin),
        new(Get, "/channels", Viewer, ApiKeyScopes.LiveRead),
        new(Get, Database + "/channels", Viewer, ApiKeyScopes.LiveRead),
        new(Get, Database + "/channels/socket", Member, ApiKeyScopes.LiveRead | ApiKeyScopes.DbWrite),
        new(Post, Database + "/channels/ticket", Member, ApiKeyScopes.LiveRead | ApiKeyScopes.DbWrite),
        new(Post, Database + "/channels/{channel}/broadcast", Member, ApiKeyScopes.DbWrite),
        new(Post, Database + "/transactions", Member, ApiKeyScopes.DbWrite),
        new(Post, Database + "/live", Viewer, ApiKeyScopes.LiveRead),
        new(Get, Database + "/live", Viewer, ApiKeyScopes.LiveRead),
        new(Get, Database + "/events", Viewer, ApiKeyScopes.LiveRead),
        new(Get, Database + "/storage", Viewer, ApiKeyScopes.DbRead),
        new(Get, Database + "/export", Viewer, ApiKeyScopes.DbRead),
        new(Get, Database + "/export/queues", Viewer, ApiKeyScopes.DbRead),
        new(Post, Database + "/evict", Member, ApiKeyScopes.DbAdmin),
        new(Post, Database + "/hydrate", Member, ApiKeyScopes.DbAdmin),
        new(Get, Backups, Admin, ApiKeyScopes.Backups),
        new(Post, Backups, Admin, ApiKeyScopes.Backups),
        new(Delete, Backups + "/{backupId}", Admin, ApiKeyScopes.Backups),
        new(Get, Backups + "/{backupId}/download", Admin, ApiKeyScopes.Backups),
        new(Post, Backups + "/{backupId}/restore", Admin, ApiKeyScopes.Backups),
        new(Get, Database + "/collections", Viewer, ApiKeyScopes.DbRead),
        new(Post, Database + "/collections", Member, ApiKeyScopes.DbAdmin),
        new(Post, Database + "/collections/bulk/create", Member, ApiKeyScopes.DbAdmin),
        new(Get, Collection, Viewer, ApiKeyScopes.DbRead),
        new(Delete, Collection, Member, ApiKeyScopes.DbAdmin),
        new(Put, Collection + "/description", Member, ApiKeyScopes.DbAdmin),
        new(Post, Collection + "/fields", Member, ApiKeyScopes.DbAdmin),
        new(Delete, Collection + "/fields/{field}", Member, ApiKeyScopes.DbAdmin),
        new(Post, Collection + "/relations", Member, ApiKeyScopes.DbAdmin),
        new(Delete, Collection + "/relations/{relation}", Member, ApiKeyScopes.DbAdmin),
        new(Get, Collection + "/indexes", Viewer, ApiKeyScopes.DbRead),
        new(Post, Collection + "/indexes", Member, ApiKeyScopes.DbAdmin),
        new(Delete, Collection + "/indexes/{index}", Member, ApiKeyScopes.DbAdmin),
        new(Get, Collection + "/documents", Viewer, ApiKeyScopes.DbRead),
        new(Post, Collection + "/documents", Member, ApiKeyScopes.DbWrite),
        new(Get, Collection + "/documents/{id}", Viewer, ApiKeyScopes.DbRead),
        new(Put, Collection + "/documents/{id}", Member, ApiKeyScopes.DbWrite),
        new(Patch, Collection + "/documents/{id}", Member, ApiKeyScopes.DbWrite),
        new(Delete, Collection + "/documents/{id}", Member, ApiKeyScopes.DbWrite),
        new(Post, Collection + "/query", Viewer, ApiKeyScopes.DbRead),
        new(Post, Collection + "/search", Viewer, ApiKeyScopes.DbRead),
        new(Get, Collection + "/search", Viewer, ApiKeyScopes.DbRead),
        new(Post, Collection + "/aggregate", Viewer, ApiKeyScopes.DbRead),
        new(Post, Collection + "/vector-search", Viewer, ApiKeyScopes.DbRead),
        new(Get, Collection + "/count", Viewer, ApiKeyScopes.DbRead),
        new(Get, Collection + "/export", Viewer, ApiKeyScopes.DbRead),
        new(Get, Collection + "/live", Viewer, ApiKeyScopes.LiveRead),
        new(Get, Collection + "/events", Viewer, ApiKeyScopes.LiveRead),
        new(Post, Collection + "/bulk/insert", Member, ApiKeyScopes.DbWrite),
        new(Post, Collection + "/bulk/update", Member, ApiKeyScopes.DbWrite),
        new(Post, Collection + "/bulk/delete", Member, ApiKeyScopes.DbWrite),
        .. FileRules,
        .. FileRules.Select(static rule => rule with { Route = TenantPrefix + rule.Route, MinimumRole = Admin }),
        new(Get, "/webhooks", Admin, ApiKeyScopes.WebhooksManage),
        new(Post, "/webhooks", Admin, ApiKeyScopes.WebhooksManage),
        new(Get, Webhook, Admin, ApiKeyScopes.WebhooksManage),
        new(Patch, Webhook, Admin, ApiKeyScopes.WebhooksManage),
        new(Delete, Webhook, Admin, ApiKeyScopes.WebhooksManage),
        new(Get, Webhook + "/deliveries", Admin, ApiKeyScopes.WebhooksManage),
        new(Post, Webhook + "/deliveries/{deliveryId}/redeliver", Admin, ApiKeyScopes.WebhooksManage),
        new(Post, Webhook + "/rotate-secret", Admin, ApiKeyScopes.WebhooksManage),
        new(Post, Webhook + "/test", Admin, ApiKeyScopes.WebhooksManage),
    ];

    private static readonly FrozenDictionary<string, ProjectAccessRule> Rules =
        Table.ToFrozenDictionary(static rule => Key(rule.Method, rule.Route), StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, FrozenDictionary<string, ProjectAccessRule>> RulesByRoute =
        Table.GroupBy(static rule => rule.Route, StringComparer.Ordinal)
            .ToFrozenDictionary(
                static group => group.Key,
                static group => group.ToFrozenDictionary(static rule => rule.Method, StringComparer.OrdinalIgnoreCase),
                StringComparer.Ordinal);

    private static readonly ConditionalWeakTable<Endpoint, EndpointRuleEntry> EndpointRules = [];

    private static readonly EndpointRuleEntry UnlistedEntry = new(null, Unlisted, null);

    public static ProjectAccessRule For(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.GetEndpoint() is not { } endpoint)
        {
            return Unlisted;
        }

        var entry = EndpointRules.GetValue(endpoint, CreateEntry);
        return entry.Resolve(context.Request.Method);
    }

    private static EndpointRuleEntry CreateEntry(Endpoint endpoint)
    {
        if (endpoint is not RouteEndpoint { RoutePattern.RawText: { } route }
            || Relative(route) is not { } relative
            || !RulesByRoute.TryGetValue(relative, out var byMethod))
        {
            return UnlistedEntry;
        }

        var methods = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods;
        if (methods is [var onlyMethod] && byMethod.TryGetValue(onlyMethod, out var onlyRule))
        {
            return new EndpointRuleEntry(onlyRule.Method, onlyRule, byMethod);
        }

        if (byMethod.Count == 1)
        {
            foreach (var pair in byMethod)
            {
                return new EndpointRuleEntry(pair.Value.Method, pair.Value, byMethod);
            }
        }

        return new EndpointRuleEntry(null, Unlisted, byMethod);
    }

    private sealed class EndpointRuleEntry(
        string? singleMethod,
        ProjectAccessRule singleRule,
        FrozenDictionary<string, ProjectAccessRule>? byMethod)
    {
        public ProjectAccessRule Resolve(string method)
        {
            if (singleMethod is not null && string.Equals(method, singleMethod, StringComparison.Ordinal))
            {
                return singleRule;
            }

            return byMethod is not null && byMethod.TryGetValue(method, out var rule)
                ? rule
                : Unlisted;
        }
    }

    public static bool IsListed(string method, string route) =>
        Relative(route) is { } relative && Rules.ContainsKey(Key(method, relative));

    public static string? Relative(string route)
    {
        ArgumentNullException.ThrowIfNull(route);
        if (string.Equals(route, ProjectPrefix, StringComparison.Ordinal))
        {
            return string.Empty;
        }

        if (route.StartsWith(ProjectPrefix + "/", StringComparison.Ordinal))
        {
            return route[ProjectPrefix.Length..];
        }

        var first = route.AsSpan().TrimStart('/');
        var end = first.IndexOf('/');
        return ApiKeyScopePolicy.IsProjectInferredRoot(end < 0 ? first : first[..end]) ? route : null;
    }

    private static string Key(string method, string route) => method.ToUpperInvariant() + " " + route;
}
