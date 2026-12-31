namespace TerraScale.Ui.Runtime;

public static class HostingCollections
{
    public const string Apps = "hosted_apps";
    public const string Releases = "hosted_releases";
    public const string State = "hosted_state";
    public const string Payments = "hosted_payments";
    public const string Users = "hosted_users";
    public const string AuthClients = "hosted_auth_clients";
    public const string AuthGrants = "hosted_auth_grants";
    public const string AuthKeys = "hosted_auth_keys";
    public const string AuthLogouts = "hosted_auth_logouts";
    public const string AppSecrets = "hosted_app_secrets";
    public const string PreviewSecrets = "hosted_preview_secrets";
    public const string GitHubTrusts = "github_trusts";
    public const string AppJobs = "hosted_app_jobs";
    public const string AppTicks = "hosted_app_ticks";
    public const string AppDescriptions = "hosted_app_descriptions";
    public const string AppAlertRules = "hosted_app_alert_rules";
    public const string AppAlertStates = "hosted_app_alert_states";
    public const string AppSymbols = "hosted_app_symbols";
    public const string AppErrorIssues = "hosted_app_error_issues";
    public const string AppErrorAlertRules = "hosted_app_error_alert_rules";
    public const string AppErrorAlertStates = "hosted_app_error_alert_states";
    public const string AssetBundles = "hosted_asset_bundles";
    public const string Domains = "hosted_domains";
    public const string DomainClaims = "hosted_domain_claims";
    public const string AppSuspensions = "hosted_app_suspensions";
    public const string AppRemovals = "hosted_app_removals";

    public static readonly string[] All =
    [
        Apps,
        Releases,
        State,
        Payments,
        Users,
        AuthClients,
        AuthGrants,
        AuthKeys,
        AuthLogouts,
        AppSecrets,
        PreviewSecrets,
        GitHubTrusts,
        AppJobs,
        AppTicks,
        AppDescriptions,
        AppAlertRules,
        AppAlertStates,
        AppSymbols,
        AppErrorIssues,
        AppErrorAlertRules,
        AppErrorAlertStates,
        AssetBundles,
        Domains,
        DomainClaims,
        AppSuspensions,
        AppRemovals,
    ];
}
