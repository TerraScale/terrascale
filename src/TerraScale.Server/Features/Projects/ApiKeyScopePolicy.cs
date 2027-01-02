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
    public const string AuthPoolsManageScope = "auth:pools:manage";
    public const string AuthSignInScope = "auth:sign-in";
    public const string AppsReadScope = "apps:read";
    public const string AppsInvokeScope = "apps:invoke";
    public const string AppsDeployScope = "apps:deploy";
    public const string AppsLogsScope = "apps:logs";
    public const string AppsSecretsScope = "apps:secrets";
    public const string AppsPreviewScope = "apps:preview";
    public const string FunctionsReadScope = "functions:read";
    public const string FunctionsInvokeScope = "functions:invoke";
    public const string FunctionsDeployScope = "functions:deploy";
    public const string FunctionsLogsScope = "functions:logs";
    public const string FunctionsSecretsScope = "functions:secrets";
    public const string FunctionsManageScope = "functions:manage";

    private const int MaxRequestedScopes = 32;

    private const string BaseScopeNames =
        "read, write, admin, db:read, db:write, db:admin, backups:manage, fn:read, fn:invoke, fn:deploy, fn:logs, "
        + "apps:read, apps:invoke, apps:deploy, apps:logs, apps:secrets, apps:preview, "
        + "files:read, files:write, files:admin, live:subscribe, webhooks:manage, tenancy:manage, metrics:read, audit:read, "
        + "auth:users:read, auth:users:write, auth:clients:manage, auth:pools:manage, auth:sign-in";

    private const string FunctionsPrefix = "functions:";

    private const string ScopeNamesWithFunctions = BaseScopeNames
        + ", functions:read, functions:invoke, functions:deploy, functions:logs, functions:secrets, functions:manage";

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
        (ApiKeyScopes.AppsSecrets, AppsSecretsScope),
        (ApiKeyScopes.AppsPreview, AppsPreviewScope),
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
        (ApiKeyScopes.AuthPoolsManage, AuthPoolsManageScope),
        (ApiKeyScopes.AuthSignIn, AuthSignInScope),
        (ApiKeyScopes.FunctionsRead, FunctionsReadScope),
        (ApiKeyScopes.FunctionsInvoke, FunctionsInvokeScope),
        (ApiKeyScopes.FunctionsDeploy, FunctionsDeployScope),
        (ApiKeyScopes.FunctionsLogs, FunctionsLogsScope),
        (ApiKeyScopes.FunctionsSecrets, FunctionsSecretsScope),
        (ApiKeyScopes.FunctionsManage, FunctionsManageScope),
    ];

    private static readonly string[] ProjectInferredRoots = ["databases", "buckets", "tenants", "webhooks", "events", "analytics", "metrics", "usage", "audit",
        "schema-templates", "schema-rollouts", "schema-rollout-jobs", "functions", "function-environments", "function-secrets", "queues", "queue-metrics"];

    public static ApiKeyScopesParseOutcome Parse(IReadOnlyList<string>? requested, bool functions)
    {
        var valid = functions ? ScopeNamesWithFunctions : BaseScopeNames;
        if (requested is null)
        {
            return new ApiKeyScopesParsed(functions ? ApiKeyScopes.LegacyAll | ApiKeyScopes.Functions : ApiKeyScopes.LegacyAll);
        }

        if (requested.Count is 0 or > MaxRequestedScopes)
        {
            return new ApiKeyScopesInvalid($"scopes must list between 1 and {MaxRequestedScopes} values from {valid}.");
        }

        var scopes = ApiKeyScopes.None;
        for (var i = 0; i < requested.Count; i++)
        {
            var scope = FromRequestedName(requested[i], functions);
            if (scope == ApiKeyScopes.None)
            {
                return new ApiKeyScopesInvalid($"scopes may only contain values from {valid}.");
            }

            scopes |= scope;
        }

        return new ApiKeyScopesParsed(scopes);
    }

    internal static bool RequestsAppUpgrade(IReadOnlyList<string>? names) =>
        names is not null && names.Any(static name => FromName(name) is ApiKeyScopes.AppsSecrets or ApiKeyScopes.AppsPreview);

    public static ApiKeyScopes FromStored(string? stored)
    {
        if (stored is null)
        {
            return ApiKeyScopes.LegacyAll;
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

    public static bool NamesFunctions(IReadOnlyList<string>? names) =>
        names is not null && names.Any(static name => name.StartsWith(FunctionsPrefix, StringComparison.Ordinal));

    public static IReadOnlyList<string>? WithoutFunctions(IReadOnlyList<string>? names) =>
        names is null ? null : [.. names.Where(static name => !name.StartsWith(FunctionsPrefix, StringComparison.Ordinal))];

    public static string Describe(ApiKeyScopes scope) => string.Join(" + ", ToNames(scope));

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

    public static ApiKeyScopes WithFunctions(ApiKeyScopes scopes)
    {
        var added = scopes;
        if ((scopes & ApiKeyScopes.Read) == ApiKeyScopes.Read)
        {
            added |= ApiKeyScopes.FunctionsRead;
        }

        if ((scopes & ApiKeyScopes.Admin) == ApiKeyScopes.Admin)
        {
            added |= ApiKeyScopes.FunctionsAdmin;
        }

        return added;
    }

    private static ApiKeyScopes FromRequestedName(string? name, bool functions) => (functions, name?.Trim().ToLowerInvariant()) switch
    {
        (true, ReadScope) => ApiKeyScopes.ReadWithFunctions,
        (true, AdminScope) => ApiKeyScopes.AdminWithFunctions,
        (false, { } offered) when offered.StartsWith(FunctionsPrefix, StringComparison.Ordinal) => ApiKeyScopes.None,
        (true or false, _) => FromName(name),
    };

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
        AuthPoolsManageScope => ApiKeyScopes.AuthPoolsManage,
        AuthSignInScope => ApiKeyScopes.AuthSignIn,
        AppsReadScope => ApiKeyScopes.AppsRead,
        AppsInvokeScope => ApiKeyScopes.AppsInvoke,
        AppsDeployScope => ApiKeyScopes.AppsDeploy,
        AppsLogsScope => ApiKeyScopes.AppsLogs,
        AppsSecretsScope => ApiKeyScopes.AppsSecrets,
        AppsPreviewScope => ApiKeyScopes.AppsPreview,
        FunctionsReadScope => ApiKeyScopes.FunctionsRead,
        FunctionsInvokeScope => ApiKeyScopes.FunctionsInvoke,
        FunctionsDeployScope => ApiKeyScopes.FunctionsDeploy,
        FunctionsLogsScope => ApiKeyScopes.FunctionsLogs,
        FunctionsSecretsScope => ApiKeyScopes.FunctionsSecrets,
        FunctionsManageScope => ApiKeyScopes.FunctionsManage,
        _ => ApiKeyScopes.None,
    };
}
