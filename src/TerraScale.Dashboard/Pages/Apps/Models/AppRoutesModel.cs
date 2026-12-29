using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Apps.Models;

public sealed record AppRouteMapEntry(
    string Host,
    string Path,
    string App,
    string TenantMode,
    IReadOnlyList<string> Reserved,
    string State,
    string Source,
    string? Reason,
    string? ConflictApp,
    DateTimeOffset? VerifiedAt,
    string? DomainId,
    string? LinkedTenantId,
    string? LinkedTenantLabel,
    AppDomainDnsRecord? VerificationRecord,
    IReadOnlyList<AppDomainDnsRecord>? HttpsRecords,
    bool IsGenerated);

public sealed record AppRouteHostGroup(
    string Host,
    bool IsWildcard,
    IReadOnlyList<AppRouteMapEntry> Routes)
{
    public bool HasSharedHost => Routes.Select(static r => r.App).Distinct(StringComparer.Ordinal).Count() > 1;
}

public sealed record AppRoutesViewModelData(
    string ProjectId,
    string? AppName,
    string? ActiveVersion,
    string? GeneratedUrl,
    string PageUrl,
    DateTimeOffset Now,
    bool CanManage,
    bool CanManageDomains,
    IReadOnlyList<string> ProjectApps,
    IReadOnlyList<AppRouteHostGroup> HostGroups,
    IReadOnlyList<AppDomainInfo> Domains,
    IReadOnlyList<TenantInfo> Tenants,
    bool TenantsAvailable,
    DashboardError? Error = null,
    DashboardError? DomainsError = null,
    bool IsLoading = false)
{
    public const string SectionId = "app-routes-section";
    public const string FragmentAction = "routes-fragment";
    public const string AddDomainAction = "domains-add";
    public const string UpdateDomainTenantAction = "domains-tenant";
    public const string VerifyDomainAction = "domains-verify";
    public const string DeleteDomainAction = "domains-delete";
    public const string AddDomainDialogId = "apps-add-domain-dialog";
    public const string AddDomainFormId = "apps-add-domain-form";

    public bool HasWildcardDomain =>
        HostGroups.Any(static g => g.IsWildcard)
        || Domains.Any(static d => AppOperationsFormat.IsWildcardHost(d.Host));

    public int TotalRoutes => HostGroups.Sum(static g => g.Routes.Count);

    public string RefreshUrl
    {
        get
        {
            var url = DashboardTabs.ActionUrl(AppsRoutes.Tab, FragmentAction, ProjectId);
            return AppName is { Length: > 0 } app ? AppOperationsFormat.AppendQuery(url, "app", app) : url;
        }
    }

    public string AddDomainUrl => SectionActionUrl(AddDomainAction);

    public string UpdateDomainTenantUrl => SectionActionUrl(UpdateDomainTenantAction);

    public string VerifyDomainUrl => SectionActionUrl(VerifyDomainAction);

    public string DeleteDomainUrl => SectionActionUrl(DeleteDomainAction);

    private string SectionActionUrl(string action)
    {
        var url = AppOperationsFormat.AppendQuery(DashboardTabs.ActionUrl(AppsRoutes.Tab, action, ProjectId), AppsRoutes.SectionQuery, AppsRoutes.SectionKey(AppSection.Routes));
        return AppName is { Length: > 0 } app ? AppOperationsFormat.AppendQuery(url, AppsRoutes.AppQuery, app) : url;
    }

    public static string TenantDialogId(string domainId) => $"apps-domain-tenant-{domainId}";

    public static string TenantFormId(string domainId) => $"apps-domain-tenant-form-{domainId}";

    public static string DeleteDialogId(string domainId) => $"apps-domain-delete-{domainId}";

    public string? ResolveTenantLabel(string? tenantId)
    {
        if (tenantId is not { Length: > 0 })
        {
            return null;
        }

        var found = Tenants.FirstOrDefault(t => string.Equals(t.Id, tenantId, StringComparison.Ordinal));
        if (found is null)
        {
            return tenantId;
        }

        return found.DisplayName.Length > 0 ? $"{found.DisplayName} ({found.ExternalId})" : found.ExternalId;
    }

    public static (string Label, string Tone) RouteStateBadge(string state) => state switch
    {
        "active" => ("Active", DashboardTones.Ok),
        "waiting_verification" => ("Waiting for domain check", DashboardTones.Warn),
        "overridden" => ("Overridden", DashboardTones.Danger),
        _ => (state, DashboardTones.Muted),
    };

    public static (string Label, string Tone) DomainStatusBadge(string status) => status switch
    {
        "verified" => ("Verified", DashboardTones.Ok),
        "pending_verification" => ("Waiting for domain check", DashboardTones.Warn),
        "claimed_by_another_project" => ("Claimed elsewhere", DashboardTones.Danger),
        "operator_managed" => ("Operator managed", DashboardTones.Info),
        _ => (status, DashboardTones.Muted),
    };

    public static (string Label, string Tone) HttpsStatusBadge(string status) => status switch
    {
        "ready" => ("HTTPS ready", DashboardTones.Ok),
        "pending" => ("Issuing certificate", DashboardTones.Info),
        "failed" => ("Certificate failed", DashboardTones.Danger),
        "awaiting_verification" => ("Waiting for domain check", DashboardTones.Muted),
        "not_managed" => ("External certificate", DashboardTones.Warn),
        _ => (status, DashboardTones.Muted),
    };

    public static string SourceLabel(string source) => source switch
    {
        "manifest" => "Manifest",
        "domain" => "Custom domain",
        "operator" => "Server route",
        _ => source,
    };

    public string AppSectionUrl(string appName) =>
        AppsRoutes.AppUrl(ProjectId, appName, AppSection.Routes);

    public string ConfirmDeleteDomain(AppDomainInfo domain)
    {
        ArgumentNullException.ThrowIfNull(domain);
        var hostPath = domain.Path == "/" ? domain.Host : $"{domain.Host}{domain.Path}";
        return ConsoleActions.ConfirmSubmit(
            DeleteDomainUrl,
            $"Removing {hostPath} stops routing requests on that address to {domain.App}. The app itself keeps running at its default address.",
            "Remove this custom domain?",
            "Remove domain",
            danger: true,
            target: hostPath,
            targetKind: "Domain",
            busyLabel: "Removing domain…");
    }
}
