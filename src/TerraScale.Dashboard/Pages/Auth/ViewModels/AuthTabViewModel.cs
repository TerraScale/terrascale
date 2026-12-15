using Microsoft.Extensions.Primitives;
using TerraScale.Dashboard.Pages.Auth.Models;
using TerraScale.Dashboard.Pages.Keys.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Auth.ViewModels;

internal static class AuthTabViewModel
{
    private const int AuditPageSize = 100;
    private const int OverviewAuditCount = 5;
    private const int MaxAuditPages = 20;

    private static readonly string[] AuditPrefixes = ["auth_page.", "oauth_client.", "feature."];

    internal static async ValueTask<AuthTabModel> LoadAsync(
        TerraScaleClient sdk,
        string projectId,
        AuthSection section,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        var projectTask = sdk.Projects.GetProjectAsync(projectId, cancellationToken);
        var pageTask = sdk.Auth.LoginPage(projectId).GetAsync(cancellationToken);
        await Task.WhenAll(projectTask, pageTask);
        var project = await projectTask switch
        {
            ProjectInfo info => info,
            ApiFailure => null,
        };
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
        var model = new AuthTabModel(
            projectId,
            project?.Name ?? "Your app",
            section,
            project?.Role is ProjectRoles.Owner or ProjectRoles.Admin,
            page,
            pageError)
        {
            IsPlatform = project is { IsPlatform: true },
        };
        return section.Key switch
        {
            AuthSections.Overview => await OverviewAsync(sdk, model, cancellationToken),
            AuthSections.LoginPage => WithApps(model, await AppsAsync(sdk, projectId, cancellationToken)),
            AuthSections.OAuth => model with { OAuth = await OAuthAsync(sdk, projectId, cancellationToken) },
            AuthSections.Features => model with { Gates = await FeatureGatesViewModel.LoadAsync(sdk, projectId, view[FeatureGatesModel.Selection], model.IsPlatform, cancellationToken) },
            AuthSections.Audit => await AuditAsync(sdk, model, AuditPageSize, cancellationToken),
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

    private static async ValueTask<AuthTabModel> OverviewAsync(TerraScaleClient sdk, AuthTabModel model, CancellationToken cancellationToken)
    {
        if (!model.CanManage)
        {
            return WithApps(model, await AppsAsync(sdk, model.ProjectId, cancellationToken));
        }

        var appsTask = AppsAsync(sdk, model.ProjectId, cancellationToken).AsTask();

        var oauthTask = PagedListing.OAuthClientsAsync(sdk, model.ProjectId, cancellationToken);
        var gatesTask = sdk.Auth.Features(model.ProjectId).ListAsync(cancellationToken);
        var auditTask = AuditAsync(sdk, model, OverviewAuditCount, cancellationToken).AsTask();
        await Task.WhenAll(appsTask, oauthTask, gatesTask, auditTask);
        var audited = await auditTask;
        return WithApps(model, await appsTask) with
        {
            OAuthCount = await oauthTask switch
            {
                IReadOnlyList<OAuthClientInfo> items => items.Count,
                ApiFailure => null,
            },
            GateCount = await gatesTask switch
            {
                IReadOnlyList<FeatureGate> items => items.Count,
                ApiFailure => null,
            },
            Audit = [.. audited.Audit.Take(OverviewAuditCount)],
            AuditError = audited.AuditError,
        };
    }

    private static async ValueTask<AppsLoad> AppsAsync(TerraScaleClient sdk, string projectId, CancellationToken cancellationToken) =>
        await sdk.Apps.ListAsync(projectId, cancellationToken) switch
        {
            HostedAppList list => new AppsLoad([.. list.Items.OrderBy(static app => app.Name, StringComparer.Ordinal)], null),
            ApiFailure failure => new AppsLoad([], DashboardErrorMapper.Map(failure)),
        };

    private static AuthTabModel WithApps(AuthTabModel model, AppsLoad apps) =>
        model with { Apps = apps.Items, AppsError = apps.Error };

    private sealed record AppsLoad(IReadOnlyList<HostedAppInfo> Items, DashboardError? Error);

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

        var found = new List<AuditLogEntry>();
        string? cursor = null;
        for (var page = 0; page < MaxAuditPages && found.Count < wanted; page++)
        {
            var outcome = await sdk.Projects.ListAuditLogsAsync(model.ProjectId, new PageOptions(AuditPageSize, cursor), cancellationToken: cancellationToken);
            switch (outcome)
            {
                case ItemPage<AuditLogEntry> items:
                    found.AddRange(items.Items.Where(static entry => AuditPrefixes.Any(prefix => entry.Action.StartsWith(prefix, StringComparison.Ordinal))));
                    cursor = items.NextCursor;
                    break;
                case ApiFailure failure:
                    return model with { AuditError = DashboardErrorMapper.Map(failure) };
            }

            if (cursor is null)
            {
                break;
            }
        }

        return model with { Audit = [.. found.Take(wanted)] };
    }
}
