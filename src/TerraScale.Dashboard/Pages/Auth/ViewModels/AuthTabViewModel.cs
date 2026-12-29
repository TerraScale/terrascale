using Microsoft.Extensions.Primitives;
using TerraScale.Dashboard.Pages.Admin.Models;
using TerraScale.Dashboard.Pages.Auth.Models;
using TerraScale.Dashboard.Pages.Keys.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Auth.ViewModels;

internal static class AuthTabViewModel
{
    internal const int AuditPageSize = 100;
    private const int OverviewAuditCount = 5;

    private const string AuditActionPrefixQuery = "auth_page.,oauth_client.,app_auth_client.,app_auth_key.,app_user.,feature.";

    internal static async ValueTask<AuthTabModel> LoadAsync(
        TerraScaleClient sdk,
        string projectId,
        AuthSection section,
        WorkspaceView view,
        ProjectInfo? initialProject,
        bool hostingEnabled,
        CancellationToken cancellationToken)
    {
        var projectTask = initialProject is null ? sdk.Projects.GetProjectAsync(projectId, cancellationToken) : null;
        var pageTask = sdk.Auth.LoginPage(projectId).GetAsync(cancellationToken);
        var knownManage = initialProject is { Role: ProjectRoles.Owner or ProjectRoles.Admin };

        Task<AppsLoad>? appsTask = null;
        Task<KeysTabModel>? oauthTask = null;
        Task<AppSignInModel>? appSignInTask = null;
        Task<FeatureGatesModel>? gatesTask = null;
        Task<PagedListingOutcome<OAuthClientInfo>>? oauthCountTask = null;
        Task<ListFeatureGatesOutcome>? gateCountTask = null;
        Task<ListPageOutcome<AuditLogEntry>>? auditTask = null;

        switch (section.Key)
        {
            case AuthSections.Overview:
                appsTask = AppsAsync(sdk, projectId, hostingEnabled, cancellationToken).AsTask();
                if (knownManage)
                {
                    oauthCountTask = PagedListing.OAuthClientsAsync(sdk, projectId, cancellationToken);
                    gateCountTask = sdk.Auth.Features(projectId).ListAsync(cancellationToken);
                    auditTask = sdk.Projects.ListAuditLogsAsync(projectId, new PageOptions(OverviewAuditCount), null, AuditActionPrefixQuery, cancellationToken);
                }
                break;
            case AuthSections.LoginPage:
                appsTask = AppsAsync(sdk, projectId, hostingEnabled, cancellationToken).AsTask();
                break;
            case AuthSections.OAuth:
                oauthTask = OAuthAsync(sdk, projectId, cancellationToken).AsTask();
                break;
            case AuthSections.AppSignIn:
                appSignInTask = AppSignInViewModel.LoadAsync(sdk, projectId, hostingEnabled, cancellationToken).AsTask();
                break;
            case AuthSections.Features:
                if (initialProject is not null)
                {
                    gatesTask = FeatureGatesViewModel.LoadAsync(sdk, projectId, view[FeatureGatesModel.Selection], initialProject.IsPlatform, cancellationToken).AsTask();
                }
                break;
            case AuthSections.Audit:
                if (knownManage)
                {
                    auditTask = sdk.Projects.ListAuditLogsAsync(projectId, new PageOptions(AuditPageSize), null, AuditActionPrefixQuery, cancellationToken);
                }
                break;
        }

        await Task.WhenAll(new Task?[] { projectTask, pageTask, appsTask, oauthTask, appSignInTask, gatesTask, oauthCountTask, gateCountTask, auditTask }.OfType<Task>());
        var project = initialProject ?? (await projectTask! switch
        {
            ProjectInfo info => info,
            ApiFailure => null,
        });
        var pageOutcome = await pageTask;
        LoginPageSettings? page = pageOutcome switch
        {
            LoginPageSettings settings => settings,
            ApiFailure => null,
        };
        DashboardError? pageError = pageOutcome switch
        {
            LoginPageSettings => null,
            ApiFailure failure => DashboardErrorMapper.Map(failure),
        };
        var canManage = project?.Role is ProjectRoles.Owner or ProjectRoles.Admin;
        var model = new AuthTabModel(
            projectId,
            project?.Name ?? "Your app",
            section,
            canManage,
            page,
            pageError)
        {
            IsPlatform = project is { IsPlatform: true },
        };

        if (section.Key == AuthSections.Overview)
        {
            var withApps = WithApps(model, await appsTask!);
            if (!canManage)
            {
                return withApps;
            }

            if (oauthCountTask is not null && gateCountTask is not null && auditTask is not null)
            {
                return ApplyOverview(withApps, await oauthCountTask, await gateCountTask, await auditTask);
            }

            return await OverviewManageAsync(sdk, withApps, cancellationToken);
        }

        return section.Key switch
        {
            AuthSections.LoginPage => WithApps(model, await appsTask!),
            AuthSections.OAuth => model with { OAuth = await oauthTask! },
            AuthSections.AppSignIn => model with { AppSignIn = await appSignInTask! },
            AuthSections.Features => model with { Gates = gatesTask is not null ? await gatesTask : await FeatureGatesViewModel.LoadAsync(sdk, projectId, view[FeatureGatesModel.Selection], model.IsPlatform, cancellationToken) },
            AuthSections.Audit => auditTask is not null ? ApplyAudit(model, await auditTask) : await AuditAsync(sdk, model, AuditPageSize, cancellationToken),
            _ => model,
        };
    }

    internal static async ValueTask<ConsoleCommandOutcome> SaveLoginPageAsync(TerraScaleClient sdk, string projectId, DashboardForm form, CancellationToken cancellationToken)
    {
        var branding = BrandingFrom(form);
        if (branding.Problem() is { } problem)
        {
            return new ConsoleInvalid("Check the login page settings", problem);
        }

        var client = sdk.Auth.LoginPage(projectId);
        return await client.GetAsync(cancellationToken) switch
        {
            LoginPageSettings current => Applied(
                await client.UpdateAsync(PlatformLoginPage.FromBranding(branding), current.Methods, cancellationToken),
                "Login page saved",
                "Your hosted sign-in page now uses these settings."),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    internal static async ValueTask<ConsoleCommandOutcome> ResetLoginPageAsync(TerraScaleClient sdk, string projectId, CancellationToken cancellationToken) =>
        Applied(
            await sdk.Auth.LoginPage(projectId).ResetAsync(cancellationToken),
            "Login page reset",
            "Your hosted sign-in page uses the default branding and sign-in methods again.");

    internal static async ValueTask<ConsoleCommandOutcome> SaveMethodsAsync(TerraScaleClient sdk, string projectId, DashboardForm form, CancellationToken cancellationToken)
    {
        var methods = AuthMethods.FromKeys(form.All("methods"));
        if (!methods.Password)
        {
            return new ConsoleInvalid("Keep email and password", "Email and password sign-in must stay enabled so every account keeps a recovery path.");
        }

        var client = sdk.Auth.LoginPage(projectId);
        return await client.GetAsync(cancellationToken) switch
        {
            LoginPageSettings current => Applied(
                await client.UpdateAsync(current.Branding, PlatformLoginPage.FromMethods(methods), cancellationToken),
                "Sign-in methods saved",
                $"People can sign in with: {string.Join(", ", methods.EnabledKeys().Select(AuthMethods.Label))}."),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    internal static AuthBranding BrandingFrom(DashboardForm form) =>
        new AuthBranding(
            form["brandName"],
            form["logoUrl"],
            Choice(form["accent"], AuthBranding.Accents),
            Choice(form["theme"], AuthBranding.Themes),
            Choice(form["layout"], AuthBranding.Layouts),
            form["heading"],
            form["subtitle"],
            form["asideTitle"],
            form["asideBody"],
            form["termsUrl"],
            form["privacyUrl"]).Normalized();

    internal static AuthBranding BrandingFrom(IQueryCollection query)
    {
        ArgumentNullException.ThrowIfNull(query);
        var branding = new AuthBranding(
            Value(query, "brandName"),
            Value(query, "logoUrl"),
            Choice(Value(query, "accent"), AuthBranding.Accents),
            Choice(Value(query, "theme"), AuthBranding.Themes),
            Choice(Value(query, "layout"), AuthBranding.Layouts),
            Value(query, "heading"),
            Value(query, "subtitle"),
            Value(query, "asideTitle"),
            Value(query, "asideBody"),
            Value(query, "termsUrl"),
            Value(query, "privacyUrl")).Normalized();
        return branding.Problem() is null ? branding : branding with { LogoUrl = SafeUrl(branding.LogoUrl), TermsUrl = SafeUrl(branding.TermsUrl), PrivacyUrl = SafeUrl(branding.PrivacyUrl) };
    }

    private static string SafeUrl(string value) => AuthBranding.IsHttpsUrl(value) && value.Length <= AuthBranding.MaxUrl ? value : string.Empty;

    private static string Value(IQueryCollection query, string key) =>
        query.TryGetValue(key, out StringValues values) && values.Count > 0 && values[0] is { } value ? value : string.Empty;

    private static string Choice(string value, IReadOnlyList<string> allowed) =>
        allowed.Contains(value, StringComparer.Ordinal) ? value : allowed[0];

    private static ConsoleCommandOutcome Applied(LoginPageOutcome outcome, string title, string message) =>
        outcome switch
        {
            LoginPageSettings => new ConsoleApplied(null, DashboardTones.Ok, message, title),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };

    private static async ValueTask<AuthTabModel> OverviewManageAsync(TerraScaleClient sdk, AuthTabModel model, CancellationToken cancellationToken)
    {
        var oauthTask = PagedListing.OAuthClientsAsync(sdk, model.ProjectId, cancellationToken);
        var gatesTask = sdk.Auth.Features(model.ProjectId).ListAsync(cancellationToken);
        var auditTask = sdk.Projects.ListAuditLogsAsync(model.ProjectId, new PageOptions(OverviewAuditCount), null, AuditActionPrefixQuery, cancellationToken);
        await Task.WhenAll(oauthTask, gatesTask, auditTask);
        return ApplyOverview(model, await oauthTask, await gatesTask, await auditTask);
    }

    private static AuthTabModel ApplyOverview(
        AuthTabModel model,
        PagedListingOutcome<OAuthClientInfo> oauthOutcome,
        ListFeatureGatesOutcome gatesOutcome,
        ListPageOutcome<AuditLogEntry> auditOutcome)
    {
        var audited = ApplyAudit(model, auditOutcome);
        return model with
        {
            OAuthCount = oauthOutcome switch
            {
                IReadOnlyList<OAuthClientInfo> items => items.Count,
                ApiFailure => null,
            },
            GateCount = gatesOutcome switch
            {
                IReadOnlyList<FeatureGate> items => model.IsPlatform ? PlatformGates.WithDefaults(items).Count : items.Count,
                ApiFailure => null,
            },
            Audit = [.. audited.Audit.Take(OverviewAuditCount)],
            AuditError = audited.AuditError,
        };
    }

    private static async ValueTask<AppsLoad> AppsAsync(TerraScaleClient sdk, string projectId, bool hostingEnabled, CancellationToken cancellationToken) =>
        !hostingEnabled
            ? new AppsLoad([], DashboardErrorMapper.Map(new ServiceUnavailable("hosting_disabled", "App hosting is disabled.", null)))
            : await sdk.Apps.ListAsync(projectId, cancellationToken) switch
            {
                HostedReleaseAppList list => new AppsLoad([.. list.Items.OrderBy(static app => app.Name, StringComparer.Ordinal)], null),
                ApiFailure failure => new AppsLoad([], DashboardErrorMapper.Map(failure)),
            };

    private static AuthTabModel WithApps(AuthTabModel model, AppsLoad apps) =>
        model with { Apps = apps.Items, AppsError = apps.Error };

    private sealed record AppsLoad(IReadOnlyList<HostedReleaseAppInfo> Items, DashboardError? Error);

    private static async ValueTask<KeysTabModel> OAuthAsync(TerraScaleClient sdk, string projectId, CancellationToken cancellationToken) =>
        await PagedListing.OAuthClientsAsync(sdk, projectId, cancellationToken) switch
        {
            IReadOnlyList<OAuthClientInfo> items => new KeysTabModel(projectId, [], null, [.. items.OrderByDescending(static client => client.CreatedAt)], null, string.Empty),
            ApiFailure failure => new KeysTabModel(projectId, [], null, [], DashboardErrorMapper.Map(failure), string.Empty),
        };

    private static async ValueTask<AuthTabModel> AuditAsync(TerraScaleClient sdk, AuthTabModel model, int wanted, CancellationToken cancellationToken)
    {
        if (!model.CanManage)
        {
            return model;
        }

        return ApplyAudit(
            model,
            await sdk.Projects.ListAuditLogsAsync(model.ProjectId, new PageOptions(wanted), null, AuditActionPrefixQuery, cancellationToken));
    }

    private static AuthTabModel ApplyAudit(AuthTabModel model, ListPageOutcome<AuditLogEntry> outcome) =>
        outcome switch
        {
            ItemPage<AuditLogEntry> items => model with { Audit = items.Items },
            ApiFailure failure => model with { AuditError = DashboardErrorMapper.Map(failure) },
        };
}
