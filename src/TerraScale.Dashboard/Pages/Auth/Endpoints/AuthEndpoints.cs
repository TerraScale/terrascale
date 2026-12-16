using TerraScale.Dashboard.Pages.Auth.Models;
using TerraScale.Dashboard.Pages.Keys.Models;
using TerraScale.Dashboard.Pages.Keys.ViewModels;
using TerraScale.Dashboard.Pages.Auth.ViewModels;
using TerraScale.Dashboard.Pages.Auth.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Auth.Endpoints;

internal static class AuthTabRenderer
{
    private static readonly HashSet<string> LiveCollections = new(StringComparer.Ordinal) { "projects", "project_members", "oauth_clients", "auth_features", "audit_logs" };

    internal static ValueTask RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, bool hostingEnabled, CancellationToken cancellationToken) =>
        RenderAsync(writer, scope, view, sectionScoped: false, hostingEnabled, cancellationToken);

    internal static async ValueTask RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, bool sectionScoped, bool hostingEnabled, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(writer);
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            await ConsoleActions.PatchNoProjectAsync(writer, scope.Tab, cancellationToken);
            return;
        }

        var section = AuthSections.Find(view[AuthSections.Query]);
        var model = await AuthTabViewModel.LoadAsync(scope.Client, projectId, section, view, scope.InitialProject, hostingEnabled && scope.User.Products.Apps, cancellationToken);
        var parameters = DashboardResponses.Parameters((nameof(AuthTab.Model), model));
        if (sectionScoped)
        {
            await writer.PatchComponentAsync<AuthTab>(parameters, SectionSelector(projectId, section.Key), DatastarPatchMode.Inner, cancellationToken);
            await writer.ExecuteScriptAsync(CloseSlideOversScript(section.Key), autoRemove: true, cancellationToken);
            return;
        }

        await scope.PatchTabAsync<AuthTab>(writer, parameters, cancellationToken);
    }

    internal static bool Accepts(DashboardLiveEvent live, WorkspaceView view)
    {
        ArgumentNullException.ThrowIfNull(live);
        ArgumentNullException.ThrowIfNull(view);
        if (string.Equals(live.Kind, DashboardLiveKinds.ProjectDeleted, StringComparison.Ordinal))
        {
            return true;
        }

        if (!string.Equals(live.Kind, DashboardLiveKinds.SystemChange, StringComparison.Ordinal)
            || live.Collection is not { } collection
            || !LiveCollections.Contains(collection))
        {
            return false;
        }

        return AuthSections.Find(view[AuthSections.Query]).Key switch
        {
            AuthSections.Overview => true,
            AuthSections.OAuth => collection is "oauth_clients" or "projects" or "project_members",
            AuthSections.Features => collection is "auth_features" or "projects" or "project_members",
            AuthSections.Audit => collection is "audit_logs" or "projects" or "project_members",
            _ => false,
        };
    }

    private static string SectionSelector(string projectId, string section) =>
        $"{DashboardTabs.MainSelector}[data-tab='{AuthSections.Tab}'][data-project='{Uri.EscapeDataString(projectId)}'] {DashboardTabs.TargetSelector}:has(> [data-section='{section}'])";

    private static string CloseSlideOversScript(string section) =>
        $"document.querySelectorAll({DashboardJson.JsString($"[data-tab=\"{AuthSections.Tab}\"][data-section=\"{section}\"] dialog.ts-slideover")}).forEach(d => {{ "
        + "if (d.open && typeof d.close === 'function') { d.close(); } "
        + "const f = d.querySelector('form'); if (f) { f.reset(); } "
        + "});";
}

public sealed class AuthTabEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, DashboardOptions options) : WorkspaceTabEndpoint(scopes, live)
{
    protected override string TabKey => AuthSections.Tab;

    protected override ValueTask RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        AuthTabRenderer.RenderAsync(writer, scope, view, options.HostingEnabled, cancellationToken);
}

public sealed class AuthStreamEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, DashboardOptions options) : WorkspaceStreamEndpoint(scopes, live)
{
    protected override string TabKey => AuthSections.Tab;

    protected override bool Accepts(DashboardLiveEvent live, WorkspaceView view) => AuthTabRenderer.Accepts(live, view);

    protected override ValueTask RenderAsync(
        DatastarWriter writer,
        DashboardTabScope scope,
        WorkspaceView view,
        DashboardLiveEvent? trigger,
        CancellationToken cancellationToken) =>
        AuthTabRenderer.RenderAsync(writer, trigger is null ? scope : scope with { InitialProject = null }, view, options.HostingEnabled, cancellationToken);
}

public abstract class AuthCommandEndpoint(DashboardTabScopes scopes) : ConsoleCommandEndpoint(scopes)
{
    protected override string TabKey => AuthSections.Tab;

    protected override ValueTask RenderTabAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        AuthTabRenderer.RenderAsync(writer, scope, view, sectionScoped: true, HttpContext.RequestServices.GetRequiredService<DashboardOptions>().HostingEnabled, cancellationToken);
}

public sealed class ChangeFeatureGateEndpoint(DashboardTabScopes scopes) : AuthCommandEndpoint(scopes)
{
    protected override string ActionPath => FeatureGatesModel.Action;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        FeatureGatesViewModel.ChangeAsync(scope.Client, projectId, form, cancellationToken);
}

public sealed class SaveLoginPageEndpoint(DashboardTabScopes scopes) : AuthCommandEndpoint(scopes)
{
    protected override string ActionPath => "login-page/save";

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        AuthTabViewModel.SaveLoginPageAsync(scope.Client, projectId, form, cancellationToken);
}

public sealed class ResetLoginPageEndpoint(DashboardTabScopes scopes) : AuthCommandEndpoint(scopes)
{
    protected override string ActionPath => "login-page/reset";

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        AuthTabViewModel.ResetLoginPageAsync(scope.Client, projectId, cancellationToken);
}

public sealed class SaveSignInMethodsEndpoint(DashboardTabScopes scopes) : AuthCommandEndpoint(scopes)
{
    protected override string ActionPath => "methods/save";

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        AuthTabViewModel.SaveMethodsAsync(scope.Client, projectId, form, cancellationToken);
}

public sealed class CreateOAuthAppEndpoint(DashboardTabScopes scopes) : AuthCommandEndpoint(scopes)
{
    protected override string ActionPath => "oauth/create";

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        KeysViewModel.CreateOAuthClientAsync(
            scope.Client,
            projectId,
            new CreateOAuthClientInput(form["name"], form.Raw("redirectUris"), ConsoleActions.FormValues(HttpContext, "scopes"), form["clientType"]),
            cancellationToken);
}

public sealed class UpdateOAuthAppEndpoint(DashboardTabScopes scopes) : AuthCommandEndpoint(scopes)
{
    protected override string ActionPath => "oauth/update";

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        KeysViewModel.UpdateOAuthClientAsync(
            scope.Client,
            projectId,
            new UpdateOAuthClientInput(form["clientId"], form["name"], form.Raw("redirectUris")),
            cancellationToken);
}

public sealed class RotateOAuthAppSecretEndpoint(DashboardTabScopes scopes) : AuthCommandEndpoint(scopes)
{
    protected override string ActionPath => "oauth/rotate-secret";

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        KeysViewModel.RotateOAuthSecretAsync(scope.Client, projectId, form["clientId"], cancellationToken);
}

public sealed class DeleteOAuthAppEndpoint(DashboardTabScopes scopes) : AuthCommandEndpoint(scopes)
{
    protected override string ActionPath => "oauth/delete";

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        KeysViewModel.DeleteOAuthClientAsync(scope.Client, projectId, form["clientId"], cancellationToken);
}
