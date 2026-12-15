using TerraScale.Dashboard.Pages.Auth.Models;
using TerraScale.Dashboard.Pages.Auth.ViewModels;
using TerraScale.Dashboard.Pages.Auth.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Auth.Endpoints;

internal static class ConsoleSignInRenderer
{
    private static readonly string Selector =
        $"{DashboardTabs.MainSelector}[data-tab='{AuthTabModel.ConsoleTab}'] {DashboardTabs.TargetSelector}";

    internal static async ValueTask RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(view);
        var section = Section(view[AuthSections.Query]);
        var model = await AuthTabViewModel.LoadAsync(scope.Client, scope.RequireProjectId, section, view, scope.InitialProject, hostingEnabled: false, cancellationToken);
        await writer.PatchComponentAsync<AuthTab>(
            DashboardResponses.Parameters((nameof(AuthTab.Model), model with { Console = true, Apps = [] })),
            Selector,
            DatastarPatchMode.Inner,
            cancellationToken);
    }

    private static AuthSection Section(string? key) =>
        AuthTab.ConsoleSections.Contains(key, StringComparer.Ordinal)
            ? AuthSections.Find(key)
            : AuthSections.Find(AuthSections.LoginPage);
}

public sealed class ConsoleSignInTabEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, DashboardOptions options) : WorkspaceTabEndpoint(scopes, live)
{
    protected override string TabKey => AuthTabModel.ConsoleTab;

    protected override ValueTask RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        ConsoleSignInRenderer.RenderAsync(writer, scope with { ProjectId = options.PlatformProjectId }, view, cancellationToken);
}

public abstract class ConsoleSignInCommandEndpoint(DashboardTabScopes scopes, DashboardOptions options) : ConsoleCommandEndpoint(scopes)
{
    protected override string TabKey => AuthTabModel.ConsoleTab;

    protected override ValueTask<DatastarResponse> ExecuteAsync(DashboardTabScope scope, DashboardForm form, WorkspaceView view, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return base.ExecuteAsync(scope with { ProjectId = options.PlatformProjectId }, form, view, cancellationToken);
    }

    protected override ValueTask RenderTabAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        ConsoleSignInRenderer.RenderAsync(writer, scope, view, cancellationToken);
}

public sealed class SaveConsoleLoginPageEndpoint(DashboardTabScopes scopes, DashboardOptions options) : ConsoleSignInCommandEndpoint(scopes, options)
{
    protected override string ActionPath => "login-page/save";

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        AuthTabViewModel.SaveLoginPageAsync(scope.Client, projectId, form, cancellationToken);
}

public sealed class ResetConsoleLoginPageEndpoint(DashboardTabScopes scopes, DashboardOptions options) : ConsoleSignInCommandEndpoint(scopes, options)
{
    protected override string ActionPath => "login-page/reset";

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        AuthTabViewModel.ResetLoginPageAsync(scope.Client, projectId, cancellationToken);
}

public sealed class SaveConsoleSignInMethodsEndpoint(DashboardTabScopes scopes, DashboardOptions options) : ConsoleSignInCommandEndpoint(scopes, options)
{
    protected override string ActionPath => "methods/save";

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        AuthTabViewModel.SaveMethodsAsync(scope.Client, projectId, form, cancellationToken);
}
