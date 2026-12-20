namespace TerraScale.Server;

public readonly record struct ApiKeyScopesParsed(ApiKeyScopes Scopes);

public readonly record struct ApiKeyScopesInvalid(string Message);

public readonly union ApiKeyScopesParseOutcome(ApiKeyScopesParsed, ApiKeyScopesInvalid);

public static class ApiKeyScopePolicy
{
    public const string ReadScope = "read";
    public const string WriteScope = "write";
    public const string AdminScope = "admin";
    public const string DbReadScope = "db:read";
    public const string DbWriteScope = "db:write";
    public const string DbAdminScope = "db:admin";
    public const string BackupsManageScope = "backups:manage";
    public const string FnReadScope = "fn:read";
    public const string FnInvokeScope = "fn:invoke";
    public const string FnDeployScope = "fn:deploy";
    public const string FnLogsScope = "fn:logs";
    public const string FilesReadScope = "files:read";
    public const string FilesWriteScope = "files:write";
    public const string FilesAdminScope = "files:admin";
    public const string LiveSubscribeScope = "live:subscribe";
    public const string WebhooksManageScope = "webhooks:manage";
    public const string TenancyManageScope = "tenancy:manage";
    public const string MetricsReadScope = "metrics:read";
    public const string AuditReadScope = "audit:read";
    public const string AuthUsersReadScope = "auth:users:read";
    public const string AuthUsersWriteScope = "auth:users:write";
    public const string AuthClientsManageScope = "auth:clients:manage";

    private const int MaxRequestedScopes = 32;

    private const string ValidScopeNames =
        "read, write, admin, db:read, db:write, db:admin, backups:manage, fn:read, fn:invoke, fn:deploy, fn:logs, "
        + "files:read, files:write, files:admin, live:subscribe, webhooks:manage, tenancy:manage, metrics:read, audit:read, "
        + "auth:users:read, auth:users:write, auth:clients:manage";

    private static readonly (ApiKeyScopes Scope, string Name)[] GranularScopes =
    [
        (ApiKeyScopes.DbRead, DbReadScope),
        (ApiKeyScopes.DbWrite, DbWriteScope),
        (ApiKeyScopes.DbAdmin, DbAdminScope),
        (ApiKeyScopes.Backups, BackupsManageScope),
        (ApiKeyScopes.AppsRead, FnReadScope),
        (ApiKeyScopes.AppsInvoke, FnInvokeScope),
        (ApiKeyScopes.AppsDeploy, FnDeployScope),
        (ApiKeyScopes.AppsLogs, FnLogsScope),
        (ApiKeyScopes.FilesRead, FilesReadScope),
        (ApiKeyScopes.FilesWrite, FilesWriteScope),
        (ApiKeyScopes.FilesAdmin, FilesAdminScope),
        (ApiKeyScopes.LiveRead, LiveSubscribeScope),
        (ApiKeyScopes.WebhooksManage, WebhooksManageScope),
        (ApiKeyScopes.TenancyManage, TenancyManageScope),
        (ApiKeyScopes.MetricsRead, MetricsReadScope),
        (ApiKeyScopes.AuditRead, AuditReadScope),
        (ApiKeyScopes.AuthUsersRead, AuthUsersReadScope),
        (ApiKeyScopes.AuthUsersWrite, AuthUsersWriteScope),
        (ApiKeyScopes.AuthClientsManage, AuthClientsManageScope),
    ];

    private static readonly string[] ProjectInferredRoots = ["databases", "buckets", "webhooks", "events", "analytics", "metrics", "usage", "audit",
        "schema-templates", "schema-rollouts", "schema-rollout-jobs"];

    public static ApiKeyScopesParseOutcome Parse(IReadOnlyList<string>? requested)
    {
        if (requested is null)
        {
            return new ApiKeyScopesParsed(ApiKeyScopes.All);
        }

        if (requested.Count is 0 or > MaxRequestedScopes)
        {
            return new ApiKeyScopesInvalid($"scopes must list between 1 and {MaxRequestedScopes} values from {ValidScopeNames}.");
        }

        var scopes = ApiKeyScopes.None;
        for (var i = 0; i < requested.Count; i++)
        {
            var scope = FromName(requested[i]);
            if (scope == ApiKeyScopes.None)
            {
                return new ApiKeyScopesInvalid($"scopes may only contain values from {ValidScopeNames}.");
            }

            scopes |= scope;
        }

        return new ApiKeyScopesParsed(scopes);
    }

    public static ApiKeyScopes FromStored(string? stored)
    {
        if (stored is null)
        {
            return ApiKeyScopes.All;
        }

        var scopes = ApiKeyScopes.None;
        foreach (var part in stored.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            scopes |= FromName(part);
        }

        return scopes;
    }

    public static string ToStored(ApiKeyScopes scopes) => string.Join(',', ToNames(scopes));

    public static IReadOnlyList<string> ToNames(ApiKeyScopes scopes)
    {
        var names = new List<string>(16);
        var remaining = scopes;
        if ((remaining & ApiKeyScopes.Read) == ApiKeyScopes.Read)
        {
            names.Add(ReadScope);
            remaining &= ~ApiKeyScopes.Read;
        }

        if ((remaining & ApiKeyScopes.Write) == ApiKeyScopes.Write)
        {
            names.Add(WriteScope);
            remaining &= ~ApiKeyScopes.Write;
        }

        if ((remaining & ApiKeyScopes.Admin) == ApiKeyScopes.Admin)
        {
            names.Add(AdminScope);
            remaining &= ~ApiKeyScopes.Admin;
        }

        if (remaining != ApiKeyScopes.None)
        {
            foreach (var (scope, name) in GranularScopes)
            {
                if ((remaining & scope) == scope)
                {
                    names.Add(name);
                }
            }
        }

        return names;
    }

    public static string Describe(ApiKeyScopes scope) => string.Join(" + ", ToNames(scope));

    public static string[] ResourceSegments(string? path)
    {
        var segments = (path ?? string.Empty).Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length > 0 && Is(segments[0], "projects"))
        {
            return segments.Length > 2 ? segments[2..] : [];
        }

        return segments.Length > 0 && IsProjectInferredRoot(segments[0]) ? segments : [];
    }

    public static bool IsProjectInferredRoot(ReadOnlySpan<char> segment)
    {
        foreach (var root in ProjectInferredRoots)
        {
            if (segment.Equals(root, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool Is(string segment, string expected) => string.Equals(segment, expected, StringComparison.OrdinalIgnoreCase);

    private static ApiKeyScopes FromName(string? name) => name?.Trim().ToLowerInvariant() switch
    {
        ReadScope => ApiKeyScopes.Read,
        WriteScope => ApiKeyScopes.Write,
        AdminScope => ApiKeyScopes.Admin,
        DbReadScope => ApiKeyScopes.DbRead,
        DbWriteScope => ApiKeyScopes.DbWrite,
        DbAdminScope => ApiKeyScopes.DbAdmin,
        BackupsManageScope => ApiKeyScopes.Backups,
        FnReadScope => ApiKeyScopes.AppsRead,
        FnInvokeScope => ApiKeyScopes.AppsInvoke,
        FnDeployScope => ApiKeyScopes.AppsDeploy,
        FnLogsScope => ApiKeyScopes.AppsLogs,
        FilesReadScope => ApiKeyScopes.FilesRead,
        FilesWriteScope => ApiKeyScopes.FilesWrite,
        FilesAdminScope => ApiKeyScopes.FilesAdmin,
        LiveSubscribeScope => ApiKeyScopes.LiveRead,
        WebhooksManageScope => ApiKeyScopes.WebhooksManage,
        TenancyManageScope => ApiKeyScopes.TenancyManage,
        MetricsReadScope => ApiKeyScopes.MetricsRead,
        AuditReadScope => ApiKeyScopes.AuditRead,
        AuthUsersReadScope => ApiKeyScopes.AuthUsersRead,
        AuthUsersWriteScope => ApiKeyScopes.AuthUsersWrite,
        AuthClientsManageScope => ApiKeyScopes.AuthClientsManage,
        _ => ApiKeyScopes.None,
    };
}
