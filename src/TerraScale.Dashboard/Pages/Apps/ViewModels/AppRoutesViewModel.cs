using TerraScale.Dashboard.Pages.Apps.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Apps.ViewModels;

internal static class AppRoutesViewModel
{
    internal static ValueTask<AppRoutesViewModelData> LoadForSectionAsync(
        AppSectionContext context,
        CancellationToken cancellationToken) =>
        LoadCoreAsync(
            context.Client,
            context.ProjectId,
            context.App.Name,
            context.CanManage,
            context.IsOwner,
            context.Now,
            context.PageUrl,
            cancellationToken);

    internal static async ValueTask<AppRoutesViewModelData> LoadAsync(
        TerraScaleClient client,
        string projectId,
        ProjectInfo? initialProject,
        string? appName,
        bool hostingEnabled,
        TimeProvider? time = null,
        string? pageUrl = null,
        CancellationToken cancellationToken = default)
    {
        var clock = time ?? TimeProvider.System;
        var now = clock.GetUtcNow();
        var resolvedPageUrl = pageUrl ?? DefaultPageUrl(projectId, appName);

        if (!hostingEnabled)
        {
            return new AppRoutesViewModelData(
                projectId,
                appName,
                null,
                null,
                resolvedPageUrl,
                now,
                false,
                false,
                [],
                [],
                [],
                [],
                false,
                DashboardErrorMapper.Map(new ServiceUnavailable("hosting_disabled", "App hosting is disabled.", null)));
        }

        ProjectInfo project;
        if (initialProject?.Id == projectId)
        {
            project = initialProject;
        }
        else
        {
            var projectOutcome = await client.Projects.GetProjectAsync(projectId, cancellationToken);
            if (projectOutcome is ApiFailure projectFailure)
            {
                return EmptyWithError(projectId, appName, resolvedPageUrl, now, DashboardErrorMapper.Map(projectFailure));
            }

            project = projectOutcome switch
            {
                ProjectInfo info => info,
                ApiFailure => default!,
            };
        }

        return await LoadCoreAsync(
            client,
            project.Id,
            appName,
            project.Role is ProjectRoles.Owner or ProjectRoles.Admin,
            project.Role is ProjectRoles.Owner,
            now,
            resolvedPageUrl,
            cancellationToken);
    }

    private static async ValueTask<AppRoutesViewModelData> LoadCoreAsync(
        TerraScaleClient client,
        string projectId,
        string? appName,
        bool canManage,
        bool canManageDomains,
        DateTimeOffset now,
        string resolvedPageUrl,
        CancellationToken cancellationToken)
    {
        var appsTask = client.Apps.ListAsync(projectId, cancellationToken);
        var domainsTask = client.Apps.ListDomainsAsync(projectId, cancellationToken);
        var tenantsTask = client.Tenancy(projectId).ListTenantsAsync(new TenantDirectoryQuery(Limit: 100), cancellationToken);

        await Task.WhenAll(appsTask, domainsTask, tenantsTask);

        var appsOutcome = await appsTask;
        if (appsOutcome is ApiFailure appsFailure)
        {
            return EmptyWithError(projectId, appName, resolvedPageUrl, now, DashboardErrorMapper.Map(appsFailure));
        }

        var appsList = UnwrapApps(appsOutcome);
        var (domains, domainsError) = UnwrapDomains(await domainsTask);
        var (tenants, tenantsAvailable) = UnwrapTenants(await tenantsTask);

        var routeTasks = appsList
            .Select(app => LoadAppRoutesAsync(client, projectId, app, cancellationToken))
            .ToArray();
        var perAppResults = await Task.WhenAll(routeTasks);

        string? activeVersion = null;
        string? generatedUrl = null;
        var entries = new List<AppRouteMapEntry>();
        var covered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (app, response) in perAppResults)
        {
            if (appName is { Length: > 0 } && string.Equals(app.Name, appName, StringComparison.Ordinal))
            {
                activeVersion = response?.Version ?? app.Version;
                generatedUrl = response?.GeneratedUrl ?? app.Url;
            }

            var defaultUrl = response?.GeneratedUrl ?? app.Url;
            if (TryExtractHost(defaultUrl, out var defaultHost))
            {
                var normalizedDefaultHost = NormalizeHost(defaultHost);
                var defaultKey = RouteKey(normalizedDefaultHost, "/", app.Name);
                if (covered.Add(defaultKey))
                {
                    entries.Add(new AppRouteMapEntry(
                        normalizedDefaultHost,
                        "/",
                        app.Name,
                        "none",
                        [],
                        "active",
                        "generated",
                        null,
                        null,
                        null,
                        null,
                        null,
                        null,
                        null,
                        null,
                        IsGenerated: true));
                }
            }

            if (response is null)
            {
                continue;
            }

            foreach (var route in response.Routes)
            {
                var host = NormalizeHost(route.Host);
                var path = NormalizePath(route.Path);
                var matchingDomain = FindDomain(domains, host, path, app.Name);
                var key = RouteKey(host, path, app.Name);
                covered.Add(key);

                entries.Add(new AppRouteMapEntry(
                    host,
                    path,
                    app.Name,
                    route.Tenant,
                    route.Reserved,
                    route.State,
                    route.Source,
                    route.Reason,
                    route.ConflictApp,
                    route.VerifiedAt ?? matchingDomain?.VerifiedAt,
                    matchingDomain?.Id,
                    matchingDomain?.TenantId,
                    ResolveTenantLabel(tenants, matchingDomain?.TenantId),
                    matchingDomain?.Verification,
                    matchingDomain?.Https.Records,
                    IsGenerated: false));
            }
        }

        foreach (var domain in domains)
        {
            var host = NormalizeHost(domain.Host);
            var path = NormalizePath(domain.Path);
            var key = RouteKey(host, path, domain.App);
            if (!covered.Add(key))
            {
                continue;
            }

            var mappedState = domain.Status switch
            {
                "verified" or "operator_managed" => "active",
                "claimed_by_another_project" => "overridden",
                _ => "waiting_verification",
            };

            entries.Add(new AppRouteMapEntry(
                host,
                path,
                domain.App,
                domain.TenantId is { Length: > 0 } ? "linked" : "none",
                [],
                mappedState,
                "domain",
                domain.Status == "verified" ? null : domain.Message,
                null,
                domain.VerifiedAt,
                domain.Id,
                domain.TenantId,
                ResolveTenantLabel(tenants, domain.TenantId),
                domain.Verification,
                domain.Https.Records,
                IsGenerated: false));
        }

        var groups = entries
            .GroupBy(static e => e.Host, StringComparer.OrdinalIgnoreCase)
            .Select(group => new AppRouteHostGroup(
                group.Key,
                AppOperationsFormat.IsWildcardHost(group.Key),
                [.. group
                    .OrderBy(static e => e.Path.Length)
                    .ThenBy(static e => e.Path, StringComparer.Ordinal)
                    .ThenBy(static e => e.App, StringComparer.Ordinal)]))
            .OrderBy(static g => g.Routes.All(static r => r.IsGenerated) ? 1 : 0)
            .ThenBy(static g => g.Host, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new AppRoutesViewModelData(
            projectId,
            appName,
            activeVersion,
            generatedUrl,
            resolvedPageUrl,
            now,
            canManage,
            canManageDomains,
            [.. appsList.Select(static a => a.Name).OrderBy(static n => n, StringComparer.Ordinal)],
            groups,
            domains,
            tenants,
            tenantsAvailable,
            Error: null,
            DomainsError: domainsError);
    }

    internal static async ValueTask<ConsoleCommandOutcome> AddDomainAsync(
        TerraScaleClient client,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken)
    {
        var host = form["host"].Trim().ToLowerInvariant();
        var rawPath = form["path"].Trim();
        var path = rawPath.Length == 0 ? "/" : rawPath;
        var app = form["app"].Trim();
        var tenantId = form["tenantId"].Trim();
        var optionalTenant = tenantId.Length == 0 ? null : tenantId;

        if (host.Length == 0 || host.Contains("://", StringComparison.Ordinal) || host.Contains('/', StringComparison.Ordinal) || host.Contains(' ', StringComparison.Ordinal))
        {
            return new ConsoleInvalid("Check the hostname", "Enter a hostname such as app.example.com or *.example.com, without https:// or a path.");
        }

        if (!path.StartsWith('/'))
        {
            return new ConsoleInvalid("Check the path", "Start the path with /, or use / for the entire host.");
        }

        if (app.Length == 0)
        {
            return new ConsoleInvalid("Choose an app", "Pick the app that should serve this domain.");
        }

        return await client.Apps.AddDomainAsync(projectId, host, path, app, optionalTenant, cancellationToken) switch
        {
            AppDomainInfo info => new ConsoleApplied(
                AppRoutesViewModelData.AddDomainDialogId,
                DashboardTones.Ok,
                info.Status == "verified"
                    ? $"{info.Host} is now active for {info.App}."
                    : $"Add the TXT record for {info.Host}, then click Verify domain.",
                "Domain added"),
            ApiFailure { Code: "app_domain_exists" } => new ConsoleInvalid("Route already exists", "This project already has a custom domain for that host and path."),
            ApiFailure { Code: "tenant_not_found" } => new ConsoleInvalid("Tenant not found", "That tenant does not exist in this project or is suspended."),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    internal static async ValueTask<ConsoleCommandOutcome> UpdateDomainTenantAsync(
        TerraScaleClient client,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken)
    {
        var domainId = form["domainId"].Trim();
        var rawTenant = form["tenantId"].Trim();
        var tenantId = rawTenant.Length == 0 ? null : rawTenant;

        if (domainId.Length == 0)
        {
            return new ConsoleInvalid("Missing domain", "Refresh Routes and try again.");
        }

        return await client.Apps.UpdateDomainAsync(projectId, domainId, tenantId, cancellationToken) switch
        {
            AppDomainInfo info => new ConsoleApplied(
                AppRoutesViewModelData.TenantDialogId(domainId),
                DashboardTones.Ok,
                info.TenantId is { Length: > 0 }
                    ? $"{info.Host} is now linked to that tenant."
                    : $"{info.Host} is no longer linked to a specific tenant.",
                "Domain updated"),
            ApiFailure { Code: "tenant_not_found" } => new ConsoleInvalid("Tenant not found", "That tenant does not exist in this project or is suspended."),
            ApiFailure { Code: "app_domain_not_found" } => new ConsoleInvalid("Domain not found", "Refresh Routes and try again."),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    internal static async ValueTask<ConsoleCommandOutcome> VerifyDomainAsync(
        TerraScaleClient client,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken)
    {
        var domainId = form["domainId"].Trim();
        if (domainId.Length == 0)
        {
            return new ConsoleInvalid("Missing domain", "Refresh Routes and try again.");
        }

        return await client.Apps.VerifyDomainAsync(projectId, domainId, cancellationToken) switch
        {
            AppDomainInfo { Status: "verified" } info => new ConsoleApplied(
                null,
                DashboardTones.Ok,
                $"{info.Host} ownership is verified.",
                "Domain verified"),
            AppDomainInfo info => new ConsoleApplied(
                null,
                DashboardTones.Warn,
                info.Message,
                "Check DNS record"),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    internal static async ValueTask<ConsoleCommandOutcome> DeleteDomainAsync(
        TerraScaleClient client,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken)
    {
        var domainId = form["domainId"].Trim();
        if (domainId.Length == 0)
        {
            return new ConsoleInvalid("Missing domain", "Refresh Routes and try again.");
        }

        return await client.Apps.DeleteDomainAsync(projectId, domainId, cancellationToken) switch
        {
            DeletedAppDomainResponse => new ConsoleApplied(
                null,
                DashboardTones.Ok,
                "The custom domain route was removed.",
                "Domain removed"),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    private static IReadOnlyList<HostedReleaseAppInfo> UnwrapApps(ListAppsOutcome outcome) => outcome switch
    {
        HostedReleaseAppList list => list.Items,
        ApiFailure => [],
    };

    private static (IReadOnlyList<AppDomainInfo> Domains, DashboardError? Error) UnwrapDomains(AppDomainListOutcome outcome) => outcome switch
    {
        AppDomainList list => (list.Items, null),
        ApiFailure failure => ([], DashboardErrorMapper.Map(failure)),
    };

    private static (IReadOnlyList<TenantInfo> Tenants, bool Available) UnwrapTenants(ListTenantsOutcome outcome) => outcome switch
    {
        TenantListResponse list => (list.Items, true),
        ApiFailure => ([], false),
    };

    private static async Task<(HostedReleaseAppInfo App, AppRoutesResponse? Routes)> LoadAppRoutesAsync(
        TerraScaleClient client,
        string projectId,
        HostedReleaseAppInfo app,
        CancellationToken cancellationToken) =>
        await client.Apps.GetRoutesAsync(projectId, app.Name, cancellationToken) switch
        {
            AppRoutesResponse response => (app, response),
            ApiFailure => (app, null),
        };

    private static AppDomainInfo? FindDomain(IReadOnlyList<AppDomainInfo> domains, string host, string path, string app) =>
        domains.FirstOrDefault(d =>
            string.Equals(NormalizeHost(d.Host), host, StringComparison.OrdinalIgnoreCase)
            && string.Equals(NormalizePath(d.Path), path, StringComparison.Ordinal)
            && string.Equals(d.App, app, StringComparison.Ordinal))
        ?? domains.FirstOrDefault(d =>
            string.Equals(NormalizeHost(d.Host), host, StringComparison.OrdinalIgnoreCase)
            && string.Equals(NormalizePath(d.Path), path, StringComparison.Ordinal));

    private static string? ResolveTenantLabel(IReadOnlyList<TenantInfo> tenants, string? tenantId)
    {
        if (tenantId is not { Length: > 0 })
        {
            return null;
        }

        var found = tenants.FirstOrDefault(t => string.Equals(t.Id, tenantId, StringComparison.Ordinal));
        if (found is null)
        {
            return tenantId;
        }

        return found.DisplayName.Length > 0 ? $"{found.DisplayName} ({found.ExternalId})" : found.ExternalId;
    }

    private static AppRoutesViewModelData EmptyWithError(
        string projectId,
        string? appName,
        string pageUrl,
        DateTimeOffset now,
        DashboardError error) =>
        new(projectId, appName, null, null, pageUrl, now, false, false, [], [], [], [], false, error);

    private static string DefaultPageUrl(string projectId, string? appName) =>
        appName is { Length: > 0 }
            ? AppsRoutes.AppUrl(projectId, appName, AppSection.Routes)
            : AppsRoutes.ListUrl(projectId);

    private static string NormalizeHost(string raw) => raw.Trim().TrimEnd('.').ToLowerInvariant();

    private static string NormalizePath(string raw) =>
        string.IsNullOrWhiteSpace(raw) ? "/" : raw.Trim();

    private static string RouteKey(string host, string path, string app) => $"{host}|{path}|{app}";

    private static bool TryExtractHost(string? url, out string host)
    {
        host = string.Empty;
        if (url is { Length: > 0 } && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Host.Length > 0)
        {
            host = uri.Host;
            return true;
        }

        return false;
    }
}
