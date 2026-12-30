using System.Globalization;
using TerraScale.Dashboard.Runtime;
using TerraScale.Ui.Components;

namespace TerraScale.Dashboard.Pages.Keys.Models;

public sealed record ScopeAction(
    string Value,
    string Label,
    string Tone,
    string Detail,
    bool Danger = false);

public sealed record ScopeDomainGroup(
    string Id,
    string Name,
    string Icon,
    IReadOnlyList<ScopeAction> Scopes);

public sealed record ScopePreset(
    string Id,
    string Label,
    string Scopes,
    string Summary,
    string Icon,
    string Accent,
    IReadOnlyList<string> PreviewScopes);

public sealed record ExpiryOption(string Value, string ShortLabel, string Label);

public sealed record KeyAccessSummary(
    string Label,
    string Tone,
    string Detail,
    int ScopeCount,
    bool IsElevated);

public static partial class KeysRoutes
{
    public const string Key = "keys";
    public const string ApiKeyFormId = "keys-api-form";
    public const string EndedNoticeId = "keys-ended-notice";
    public const string CloseEndedAction = "ended/close";
    public const string RemoveEndedNoticeScript = "document.getElementById('" + EndedNoticeId + "')?.remove()";
    public const string OAuthFormId = "keys-oauth-form";
    public const int MaxApiKeyNameLength = 80;
    public const int MaxNameLength = 80;

    public const string ScopeRequiredMessage = "Choose at least one permission before creating the key.";

    public const string DefaultExpiryDays = "90";
    public const string DefaultExpiryLabel = "90 days";
    public const string DefaultPresetId = "readonly";

    public const string BackendPresetScopes = "db:read db:write files:read files:write live:subscribe";
    public const string EdgeFunctionsPresetScopes = "fn:read fn:invoke fn:logs db:read db:write";
    public const string CiDeployPresetScopes = "fn:deploy fn:logs db:admin tenancy:manage";
    public const string ReadOnlyPresetScopes = "read";
    public const string LegacyAdminScopes = "read write admin";
    public const string FullAccessPresetScopes = LegacyAdminScopes + " apps:secrets apps:preview";

    private const string ScopeExpandMap =
        "{read:['db:read','fn:read','files:read','live:subscribe','metrics:read'],"
        + "write:['db:write','files:write'],"
        + "admin:['db:admin','backups:manage','fn:invoke','fn:deploy','fn:logs',"
        + "'files:admin','webhooks:manage','tenancy:manage','audit:read','auth:users:read','auth:users:write','auth:clients:manage','auth:pools:manage','auth:sign-in']}";

    public static readonly IReadOnlyList<string> GranularApiKeyScopes =
    [
        ApiKeyScopes.DbRead,
        ApiKeyScopes.DbWrite,
        ApiKeyScopes.DbAdmin,
        ApiKeyScopes.BackupsManage,
        ApiKeyScopes.FnRead,
        ApiKeyScopes.FnInvoke,
        ApiKeyScopes.FnDeploy,
        ApiKeyScopes.FnLogs,
        ApiKeyScopes.AppsSecrets,
        ApiKeyScopes.AppsPreview,
        ApiKeyScopes.FilesRead,
        ApiKeyScopes.FilesWrite,
        ApiKeyScopes.FilesAdmin,
        ApiKeyScopes.LiveSubscribe,
        ApiKeyScopes.WebhooksManage,
        ApiKeyScopes.TenancyManage,
        ApiKeyScopes.MetricsRead,
        ApiKeyScopes.AuditRead,
        ApiKeyScopes.AuthUsersRead,
        ApiKeyScopes.AuthUsersWrite,
        ApiKeyScopes.AuthClientsManage,
        ApiKeyScopes.AuthPoolsManage,
        ApiKeyScopes.AuthSignIn,
    ];

    public static readonly IReadOnlyList<string> ApiKeyScopeOptions =
    [
        ApiKeyScopes.Read,
        ApiKeyScopes.Write,
        ApiKeyScopes.Admin,
        .. GranularApiKeyScopes,
    ];

    public static readonly IReadOnlyList<string> DefaultApiKeyScopes =
    [
        ApiKeyScopes.DbRead,
        ApiKeyScopes.FnRead,
        ApiKeyScopes.FilesRead,
        ApiKeyScopes.LiveSubscribe,
        ApiKeyScopes.MetricsRead,
    ];

    public static readonly IReadOnlyList<ScopeDomainGroup> ScopeDomains =
    [
        new(
            "databases",
            "Databases & docs",
            "Database",
            [
                new(ApiKeyScopes.DbRead, "Read", "teal", "Reads documents, collections and their structure."),
                new(ApiKeyScopes.DbWrite, "Write", "cobalt", "Adds, changes and deletes documents."),
                new(ApiKeyScopes.DbAdmin, "Schema & DBs", "amber", "Creates, changes and deletes databases and collections.", Danger: true),
                new(ApiKeyScopes.BackupsManage, "Backups", "amber", "Creates, restores and deletes backups.", Danger: true),
            ]),
        new(
            "functions",
            "Functions & apps",
            "Zap",
            [
                new(ApiKeyScopes.FnRead, "Read", "teal", "Sees functions and apps and their settings."),
                new(ApiKeyScopes.FnInvoke, "Invoke", "cobalt", "Runs functions."),
                new(ApiKeyScopes.FnDeploy, "Deploy", "amber", "Publishes new versions of functions and apps.", Danger: true),
                new(ApiKeyScopes.FnLogs, "Logs", "cobalt", "Reads what functions and apps write to their logs."),
                new(ApiKeyScopes.AppsPreview, "Previews", "cobalt", "Uploads blobs and creates or removes app preview deployments."),
                new(ApiKeyScopes.AppsSecrets, "Secrets", "amber", "Lists, sets and deletes encrypted app secrets.", Danger: true),
            ]),
        new(
            "files",
            "Files & buckets",
            "FolderOpen",
            [
                new(ApiKeyScopes.FilesRead, "Read", "teal", "Lists and downloads files."),
                new(ApiKeyScopes.FilesWrite, "Upload & delete", "cobalt", "Uploads and deletes files."),
                new(ApiKeyScopes.FilesAdmin, "Buckets", "amber", "Creates, changes and deletes buckets.", Danger: true),
            ]),
        new(
            "realtime",
            "Realtime & webhooks",
            "RadioTower",
            [
                new(ApiKeyScopes.LiveSubscribe, "Live subscribe", "teal", "Gets changes to documents as they happen."),
                new(ApiKeyScopes.WebhooksManage, "Webhooks", "amber", "Creates, changes and deletes webhooks.", Danger: true),
            ]),
        new(
            "tenancy",
            "Tenancy & observability",
            "Shield",
            [
                new(ApiKeyScopes.TenancyManage, "Tenants & schemas", "amber", "Creates and deletes tenants and changes their collections.", Danger: true),
                new(ApiKeyScopes.MetricsRead, "Metrics", "teal", "Reads request numbers, errors and response times."),
                new(ApiKeyScopes.AuditRead, "Audit log", "amber", "Reads who did what in this project.", Danger: true),
            ]),
        new(
            "app-auth",
            "App sign-in",
            "Fingerprint",
            [
                new(ApiKeyScopes.AuthUsersRead, "Read users", "teal", "Reads the people who signed up in your app."),
                new(ApiKeyScopes.AuthUsersWrite, "Disable & sign out users", "amber", "Disables people in your app and signs them out.", Danger: true),
                new(ApiKeyScopes.AuthClientsManage, "Sign-in clients", "amber", "Creates, changes and deletes the apps that people sign in to.", Danger: true),
                new(ApiKeyScopes.AuthPoolsManage, "User pools", "amber", "Creates, changes and deletes user pools, with their provider secrets and all their users.", Danger: true),
                new(ApiKeyScopes.AuthSignIn, "Sign-in for user pools", "sky", "Signs your users up and in, refreshes and checks sessions, and resets passwords. For your server only."),
            ]),
    ];

    public static readonly ScopeDomainGroup FunctionsDomain = new(
        "database-functions",
        "Database functions",
        "Zap",
        [
            new(ApiKeyScopes.FunctionsRead, "Read", "teal", "Reads functions and their versions."),
            new(ApiKeyScopes.FunctionsInvoke, "Call & test", "cobalt", "Calls and tests functions."),
            new(ApiKeyScopes.FunctionsLogs, "Calls & logs", "cobalt", "Reads past calls and what functions logged."),
            new(ApiKeyScopes.FunctionsDeploy, "Deploy", "amber", "Uploads versions and chooses the one that runs.", Danger: true),
            new(ApiKeyScopes.FunctionsManage, "Data access", "amber", "Changes what functions may reach, and deletes them.", Danger: true),
        ]);

    public static readonly IReadOnlyList<ScopeDomainGroup> ScopeDomainsWithFunctions = [.. ScopeDomains, FunctionsDomain];

    internal static readonly IReadOnlyList<ScopeDomainGroup> LegacyDomains =
    [
        .. ScopeDomains.Select(static group => group with
        {
            Scopes = [.. group.Scopes.Where(static scope => scope.Value is not (ApiKeyScopes.AppsSecrets or ApiKeyScopes.AppsPreview))],
        }),
    ];

    internal static readonly IReadOnlyList<ScopeDomainGroup> LegacyDomainsWithFunctions = [.. LegacyDomains, FunctionsDomain];

    public static readonly IReadOnlyList<ScopePillOption> ApiKeyScopePillOptions =
    [
        .. ScopeDomains.SelectMany(static domain => domain.Scopes.Select(
            scope => new ScopePillOption(scope.Value, scope.Value, scope.Label, domain.Name, Danger: scope.Danger))),
    ];

    public static readonly IReadOnlyList<ScopePreset> ScopePresets =
    [
        new(
            "readonly",
            "Read only",
            ReadOnlyPresetScopes,
            "Can read documents, files and metrics. Cannot change anything.",
            "Activity",
            "teal",
            [ApiKeyScopes.DbRead, ApiKeyScopes.FnRead, ApiKeyScopes.FilesRead, ApiKeyScopes.LiveSubscribe, ApiKeyScopes.MetricsRead]),
        new(
            "backend",
            "Backend",
            BackendPresetScopes,
            "Can read, add, change and delete documents and files. For your own server.",
            "Database",
            "cobalt",
            [ApiKeyScopes.DbRead, ApiKeyScopes.DbWrite, ApiKeyScopes.FilesRead, ApiKeyScopes.FilesWrite, ApiKeyScopes.LiveSubscribe]),
        new(
            "edge",
            "Edge functions",
            EdgeFunctionsPresetScopes,
            "Can run functions, read their logs, and read and change documents.",
            "Zap",
            "sky",
            [ApiKeyScopes.FnRead, ApiKeyScopes.FnInvoke, ApiKeyScopes.FnLogs, ApiKeyScopes.DbRead, ApiKeyScopes.DbWrite]),
        new(
            "ci",
            "CI / Deploy",
            CiDeployPresetScopes,
            "Can publish functions, and change or delete databases, collections and tenants. For a build server.",
            "Rocket",
            "amber",
            [ApiKeyScopes.FnDeploy, ApiKeyScopes.FnLogs, ApiKeyScopes.DbAdmin, ApiKeyScopes.TenancyManage]),
        new(
            "full",
            "Full access",
            FullAccessPresetScopes,
            "Can do everything in this project, including deleting data. Give it to no one else.",
            "Shield",
            "amber",
            [ApiKeyScopes.Read, ApiKeyScopes.Write, ApiKeyScopes.Admin, ApiKeyScopes.AppsSecrets, ApiKeyScopes.AppsPreview]),
    ];

    public static readonly IReadOnlyList<ScopePreset> EmptyStateStarters =
    [
        new(
            "starter-analytics",
            "Read only",
            ReadOnlyPresetScopes,
            "Read documents, files and metrics. Cannot change anything",
            "Activity",
            "teal",
            [ApiKeyScopes.DbRead, ApiKeyScopes.MetricsRead, ApiKeyScopes.FilesRead, ApiKeyScopes.FnRead, ApiKeyScopes.LiveSubscribe]),
        new(
            "starter-backend",
            "Backend",
            BackendPresetScopes,
            "Read, add, change and delete documents and files from your own server",
            "Database",
            "cobalt",
            [ApiKeyScopes.DbRead, ApiKeyScopes.DbWrite, ApiKeyScopes.FilesRead, ApiKeyScopes.FilesWrite, ApiKeyScopes.LiveSubscribe]),
        new(
            "starter-edge",
            "Edge functions",
            EdgeFunctionsPresetScopes,
            "Run functions, read their logs, and read and change documents",
            "Zap",
            "sky",
            [ApiKeyScopes.FnRead, ApiKeyScopes.FnInvoke, ApiKeyScopes.FnLogs, ApiKeyScopes.DbRead, ApiKeyScopes.DbWrite]),
    ];

    public static readonly IReadOnlyList<ExpiryOption> ExpiryChipOptions =
    [
        new("7", "7d", "7 days"),
        new("30", "30d", "30 days"),
        new("90", "90d", "90 days"),
        new("365", "1y", "1 year"),
        new(string.Empty, "Never", "Never expires"),
    ];

    public static readonly IReadOnlyList<(string Value, string Label)> ExpiryOptions =
    [
        .. ExpiryChipOptions.Select(static option => (option.Value, option.Label)),
    ];

    public static readonly IReadOnlyList<string> OAuthScopeOptions = ["openid", "profile", "email", "offline_access"];

    public static readonly IReadOnlyList<ScopePillOption> OAuthScopePillOptions =
    [
        new("openid", "openid", "Confirm identity"),
        new("profile", "profile", "Read name and profile"),
        new("email", "email", "Read email and verification status"),
        new("offline_access", "offline_access", "Stay signed in between visits"),
    ];

    public static readonly IReadOnlyList<ScopePillOption> OAuthClientTypeOptions =
    [
        new("public", "Public", "SPA or mobile (PKCE)"),
        new("confidential", "Confidential", "Server with secret"),
    ];

    public static readonly IReadOnlyList<string> DefaultOAuthClientType = ["public"];

    public const string ApplyPresetScript =
        "const picker = el.closest('[data-scope-picker]'); "
        + "if (!picker) return; "
        + "const map = " + ScopeExpandMap + "; "
        + "const wanted = new Set(el.dataset.scopes.split(' ').flatMap(s => map[s] || [s])); "
        + "picker.querySelectorAll('input[name=scopes]').forEach(box => box.checked = wanted.has(box.value)); "
        + "picker.dispatchEvent(new Event('change'));";

    public const string OpenWithPresetScript =
        "const dialog = document.getElementById('" + ApiKeyFormId + "'); "
        + "const picker = dialog?.querySelector('[data-scope-picker]'); "
        + "if (picker) { "
        + "const map = " + ScopeExpandMap + "; "
        + "const wanted = new Set(el.dataset.scopes.split(' ').flatMap(s => map[s] || [s])); "
        + "picker.querySelectorAll('input[name=scopes]').forEach(box => box.checked = wanted.has(box.value)); "
        + "picker.dispatchEvent(new Event('change')); "
        + "}";

    public const string SelectExpiryScript =
        "const picker = el.closest('[data-scope-picker]'); "
        + "const sel = picker?.querySelector('#keys-api-expiry'); "
        + "if (sel) { sel.value = el.dataset.expiry || ''; picker.dispatchEvent(new Event('change')); }";

    public const string SyncDialogScript =
        "const form = el.closest('form'); "
        + "if (!form) return; "
        + "const map = " + ScopeExpandMap + "; "
        + "const boxes = [...el.querySelectorAll('input[name=scopes]')]; "
        + "const checked = boxes.filter(b => b.checked); "
        + "const set = new Set(checked.map(b => b.value)); "
        + "const key = [...set].sort().join(' '); "
        + "el.querySelectorAll('[data-scopes]').forEach(chip => { "
        + "const target = [...new Set(chip.dataset.scopes.split(' ').flatMap(s => map[s] || [s]))].sort().join(' '); "
        + "chip.setAttribute('aria-pressed', String(target === key)); "
        + "}); "
        + "const chosen = el.querySelector('[data-scopes][aria-pressed=true]'); "
        + "const submit = form.querySelector('[data-submit-label]'); "
        + "if (submit && form.getAttribute('aria-busy') !== 'true') submit.textContent = 'Create key: ' + (chosen ? chosen.dataset.label.toLowerCase() : checked.length === 0 ? 'no permissions' : checked.length + (checked.length === 1 ? ' permission' : ' permissions')); "
        + "el.querySelectorAll('[data-domain]').forEach(dom => { "
        + "const all = [...dom.querySelectorAll('input[name=scopes]')]; "
        + "const on = all.filter(b => b.checked); "
        + "const badge = dom.querySelector('[data-domain-count]'); "
        + "if (badge) { "
        + "badge.textContent = on.length + '/' + all.length; "
        + "badge.classList.toggle('has-active', on.length > 0); "
        + "badge.classList.toggle('has-danger', on.some(b => b.dataset.danger === 'true')); "
        + "} "
        + "}); "
        + "const err = el.querySelector('[data-scope-error]'); "
        + "if (err && checked.length > 0) { err.textContent = ''; err.hidden = true; } "
        + "const sel = form.querySelector('#keys-api-expiry'); "
        + "const expVal = sel ? sel.value : ''; "
        + "el.querySelectorAll('[data-expiry]').forEach(btn => btn.setAttribute('aria-pressed', String((btn.dataset.expiry || '') === expVal))); "
        + "const expLabel = sel?.selectedOptions?.[0]?.textContent || 'Never expires'; "
        + "const summary = form.querySelector('[data-keys-summary]'); "
        + "if (!summary) return; "
        + "const cnt = summary.querySelector('[data-summary-count]'); if (cnt) cnt.textContent = String(checked.length); "
        + "const exp = summary.querySelector('[data-summary-expiry]'); if (exp) exp.textContent = expLabel; "
        + "const empty = summary.querySelector('[data-summary-empty]'); if (empty) empty.hidden = checked.length > 0; "
        + "summary.querySelectorAll('[data-summary-scope]').forEach(c => c.hidden = !set.has(c.dataset.summaryScope)); "
        + "summary.querySelectorAll('[data-summary-domain]').forEach(g => g.hidden = !g.querySelector('[data-summary-scope]:not([hidden])')); "
        + "const elevated = checked.filter(b => b.dataset.danger === 'true').map(b => b.value); "
        + "const caution = summary.querySelector('[data-summary-caution]'); "
        + "if (caution) { "
        + "caution.hidden = elevated.length === 0; "
        + "const det = caution.querySelector('[data-summary-caution-detail]'); "
        + "if (det && elevated.length > 0) { "
        + "det.textContent = 'Review these scopes before creating the key: ' + elevated.join(', ') + '.'; "
        + "} "
        + "}";

    public const string CloseSlideOversScript =
        "document.querySelectorAll('[data-tab=\"keys\"] dialog.ts-slideover').forEach(d => { "
        + "if (d.open && typeof d.close === 'function') { d.close(); } "
        + "const f = d.querySelector('form'); if (f) { f.reset(); } "
        + "const err = d.querySelector('[data-scope-error]'); if (err) { err.textContent = ''; err.hidden = true; } "
        + "const picker = d.querySelector('[data-scope-picker]'); if (picker) { picker.dispatchEvent(new Event('change')); } "
        + "});";

    private static readonly HashSet<string> ValidScopes = new([.. ApiKeyScopeOptions, .. FunctionsDomain.Scopes.Select(static scope => scope.Value)], StringComparer.Ordinal);

    private static readonly HashSet<string> DefaultScopeSet = new(DefaultApiKeyScopes, StringComparer.Ordinal);

    private static readonly string[] ReadExpanded =
    [
        ApiKeyScopes.DbRead,
        ApiKeyScopes.FnRead,
        ApiKeyScopes.FilesRead,
        ApiKeyScopes.LiveSubscribe,
        ApiKeyScopes.MetricsRead,
    ];

    private static readonly string[] WriteExpanded =
    [
        ApiKeyScopes.DbWrite,
        ApiKeyScopes.FilesWrite,
    ];

    private static readonly string[] AdminExpanded =
    [
        ApiKeyScopes.DbAdmin,
        ApiKeyScopes.BackupsManage,
        ApiKeyScopes.FnInvoke,
        ApiKeyScopes.FnDeploy,
        ApiKeyScopes.FnLogs,
        ApiKeyScopes.FilesAdmin,
        ApiKeyScopes.WebhooksManage,
        ApiKeyScopes.TenancyManage,
        ApiKeyScopes.AuditRead,
        ApiKeyScopes.AuthUsersRead,
        ApiKeyScopes.AuthUsersWrite,
        ApiKeyScopes.AuthClientsManage,
        ApiKeyScopes.AuthPoolsManage,
        ApiKeyScopes.AuthSignIn,
    ];

    private static readonly HashSet<string> DangerScopes = new(
        [
            ApiKeyScopes.Admin,
            ApiKeyScopes.FunctionsDeploy,
            ApiKeyScopes.FunctionsManage,
            ApiKeyScopes.DbAdmin,
            ApiKeyScopes.BackupsManage,
            ApiKeyScopes.FnDeploy,
            ApiKeyScopes.AppsSecrets,
            ApiKeyScopes.FilesAdmin,
            ApiKeyScopes.WebhooksManage,
            ApiKeyScopes.TenancyManage,
            ApiKeyScopes.AuditRead,
            ApiKeyScopes.AuthUsersWrite,
            ApiKeyScopes.AuthClientsManage,
            ApiKeyScopes.AuthPoolsManage,
            ApiKeyScopes.AuthSignIn,
        ],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> WriteOrFnScopes = new(
        [
            ApiKeyScopes.Write,
            ApiKeyScopes.FunctionsInvoke,
            ApiKeyScopes.FunctionsLogs,
            ApiKeyScopes.DbWrite,
            ApiKeyScopes.FilesWrite,
            ApiKeyScopes.FnInvoke,
            ApiKeyScopes.FnLogs,
            ApiKeyScopes.AppsPreview,
        ],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> BackendExpandedSet = new(
        [ApiKeyScopes.DbRead, ApiKeyScopes.DbWrite, ApiKeyScopes.FilesRead, ApiKeyScopes.FilesWrite, ApiKeyScopes.LiveSubscribe],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> EdgeExpandedSet = new(
        [ApiKeyScopes.FnRead, ApiKeyScopes.FnInvoke, ApiKeyScopes.FnLogs, ApiKeyScopes.DbRead, ApiKeyScopes.DbWrite],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> CiExpandedSet = new(
        [ApiKeyScopes.FnDeploy, ApiKeyScopes.FnLogs, ApiKeyScopes.DbAdmin, ApiKeyScopes.TenancyManage],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> ReadExpandedSet = new(ReadExpanded, StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> ReadWriteExpandedSet = new(
        [.. ReadExpanded, .. WriteExpanded],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> Collections = new(StringComparer.Ordinal) { "project_members", "api_keys", "projects" };

    public static string SubmitWithScope(string url) =>
        "const boxes = [...el.querySelectorAll('input[name=scopes]')]; "
        + "const chosen = boxes.some(box => box.checked); "
        + "const err = el.querySelector('[data-scope-error]'); "
        + $"if (err) {{ err.textContent = chosen ? '' : {DashboardJson.JsString(ScopeRequiredMessage)}; err.hidden = chosen; }} "
        + $"if (chosen) {{ {ConsoleActions.Submit(url)}; }} "
        + "else { boxes[0]?.closest('details')?.setAttribute('open', ''); boxes[0]?.focus(); }";

    public static bool Relevant(DashboardLiveEvent live)
    {
        ArgumentNullException.ThrowIfNull(live);
        return string.Equals(live.Kind, DashboardLiveKinds.ProjectDeleted, StringComparison.Ordinal)
            || (string.Equals(live.Kind, DashboardLiveKinds.SystemChange, StringComparison.Ordinal)
                && live.Collection is { } collection
                && Collections.Contains(collection));
    }

    public static string ActionUrl(string action, string projectId) =>
        ConsoleActions.Url(Key, action, projectId);

    public static bool TryExpiry(string raw, DateTimeOffset now, out DateTimeOffset? expiresAt)
    {
        ArgumentNullException.ThrowIfNull(raw);
        expiresAt = null;
        if (raw.Length == 0)
        {
            return true;
        }

        if (!ExpiryOptions.Any(option => string.Equals(option.Value, raw, StringComparison.Ordinal))
            || !int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var days))
        {
            return false;
        }

        expiresAt = now.AddDays(days);
        return true;
    }

    public static bool IsKnownApiKeyScope(string scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return ValidScopes.Contains(scope);
    }

    public static bool IsDefaultScope(string scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return DefaultScopeSet.Contains(scope);
    }

    public static bool IsElevated(ApiKeyInfo key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return key.Scopes is not { Count: > 0 } scopes
            || scopes.Any(static scope => DangerScopes.Contains(scope.Trim()));
    }

    public static IReadOnlySet<string> ExpandScopes(IReadOnlyList<string>? scopes)
    {
        if (scopes is not { Count: > 0 })
        {
            scopes = [ApiKeyScopes.Read, ApiKeyScopes.Write, ApiKeyScopes.Admin];
        }

        var expanded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in scopes)
        {
            var token = raw.Trim();
            if (token.Length == 0)
            {
                continue;
            }

            if (string.Equals(token, ApiKeyScopes.Read, StringComparison.OrdinalIgnoreCase))
            {
                expanded.UnionWith(ReadExpanded);
            }
            else if (string.Equals(token, ApiKeyScopes.Write, StringComparison.OrdinalIgnoreCase))
            {
                expanded.UnionWith(WriteExpanded);
            }
            else if (string.Equals(token, ApiKeyScopes.Admin, StringComparison.OrdinalIgnoreCase))
            {
                expanded.UnionWith(AdminExpanded);
            }
            else
            {
                expanded.Add(token);
            }
        }

        return expanded;
    }

    public static KeyAccessSummary DescribeAccess(ApiKeyInfo key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var expanded = ExpandScopes(key.Scopes);
        var isElevated = IsElevated(key);
        var hasWriteOrFn = expanded.Any(static scope => WriteOrFnScopes.Contains(scope));
        var tone = isElevated ? "amber" : hasWriteOrFn ? "cobalt" : "teal";
        var detail = ScopesText(key);

        if (expanded.IsSupersetOf(GranularApiKeyScopes))
        {
            return new("Full access", "amber", detail, expanded.Count, true);
        }

        if (expanded.SetEquals(BackendExpandedSet))
        {
            return new("Backend", "cobalt", detail, expanded.Count, false);
        }

        if (expanded.SetEquals(EdgeExpandedSet))
        {
            return new("Edge functions", "cobalt", detail, expanded.Count, false);
        }

        if (expanded.SetEquals(CiExpandedSet))
        {
            return new("CI / Deploy", "amber", detail, expanded.Count, true);
        }

        if (expanded.SetEquals(ReadExpandedSet))
        {
            return new("Read only", "teal", detail, expanded.Count, false);
        }

        if (expanded.SetEquals(ReadWriteExpandedSet))
        {
            return new("Read & write", "cobalt", detail, expanded.Count, false);
        }

        if (expanded.Count == 1)
        {
            return new(expanded.First(), tone, detail, 1, isElevated);
        }

        var prefix = isElevated ? "Elevated" : hasWriteOrFn ? "Write" : "Read";
        return new($"{prefix} · {expanded.Count} scopes", tone, detail, expanded.Count, isElevated);
    }

    public static string ScopesText(ApiKeyInfo key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return key.Scopes is { Count: > 0 } scopes
            ? string.Join(", ", ExpandScopes(scopes).OrderBy(static scope => scope, StringComparer.Ordinal))
            : "read, write, admin";
    }

    public static string FilterSearchText(ApiKeyInfo key, KeyAccessSummary access)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(access);
        var expanded = ExpandScopes(key.Scopes);
        return DashboardFilter.Text(key.Name, key.Id, access.Label, access.Detail, DescribeTenants(key), JoinList(key.Tenants?.Ids), string.Join(' ', expanded));
    }

    public static IReadOnlyList<string> ParseRedirectUris(string raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        return [.. raw.Split(['\n', '\r', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal)];
    }
}
