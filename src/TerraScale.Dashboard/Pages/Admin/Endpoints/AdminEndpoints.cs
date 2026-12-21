using TerraScale.Dashboard.Pages.Admin.Models;
using TerraScale.Dashboard.Pages.Admin.ViewModels;
using TerraScale.Dashboard.Pages.Admin.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Admin.Endpoints;

internal static class AdminRenderer
{
    private static readonly string Selector =
        $"{DashboardTabs.MainSelector}[data-tab='{AdminTabModel.Tab}'] {DashboardTabs.TargetSelector}";

    internal static ValueTask<AdminTabModel> LoadAsync(DashboardTabScope scope, DashboardOptions options, WorkspaceView view, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(view);
        return AdminTabViewModel.LoadAsync(scope, options.PlatformProjectId, view, cancellationToken);
    }

    internal static async ValueTask RenderAdminAsync(DatastarWriter writer, DashboardTabScope scope, DashboardOptions options, WorkspaceView view, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(writer);
        var model = await LoadAsync(scope, options, view, cancellationToken);
        await writer.PatchComponentAsync<AdminTab>(
            DashboardResponses.Parameters((nameof(AdminTab.Model), model)),
            Selector,
            DatastarPatchMode.Inner,
            cancellationToken);
    }
}

public sealed class AdminTabEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, DashboardOptions options) : WorkspaceTabEndpoint(scopes, live)
{
    protected override string TabKey => AdminTabModel.Tab;

    protected override ValueTask RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        AdminRenderer.RenderAdminAsync(writer, scope with { ProjectId = options.PlatformProjectId }, options, view, cancellationToken);
}

public sealed class ChangePlatformGateEndpoint(DashboardTabScopes scopes, DashboardOptions options) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => AdminTabModel.Tab;

    protected override string ActionPath => AdminTabModel.Action;

    protected override async ValueTask<DatastarResponse> ExecuteAsync(DashboardTabScope scope, DashboardForm form, WorkspaceView view, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var adminScope = scope with { ProjectId = options.PlatformProjectId };
        var outcome = await AdminTabViewModel.ChangeAsync(adminScope, options.PlatformProjectId, form, cancellationToken);
        return outcome switch
        {
            ConsoleRevealed revealed => Applied(adminScope, view, revealed.Reveal, revealed.ResetFormId, revealed.Tone, revealed.Message, revealed.Title),
            ConsoleApplied applied => Applied(adminScope, view, null, applied.ResetFormId, applied.Tone, applied.Message, applied.Title),
            ConsoleInvalid invalid => DashboardResponses.Toast(DashboardTones.Warn, invalid.Message, invalid.Title),
            ConsoleApiFailed failed => DashboardErrorMapper.Toast(failed.Failure),
            ConsoleRedirected redirected => DatastarResults.Redirect(redirected.Url),
        };
    }

    private DatastarResponse Applied(
        DashboardTabScope scope,
        WorkspaceView view,
        SecretReveal? reveal,
        string? resetFormId,
        string tone,
        string message,
        string title) =>
        DatastarResults.Stream(async (writer, cancellationToken) =>
        {
            await AdminRenderer.RenderAdminAsync(writer, scope, options, view, cancellationToken);
            if (reveal is not null)
            {
                await reveal.PatchAsync(writer, cancellationToken);
            }

            if (resetFormId is { Length: > 0 })
            {
                await DashboardResponses.ResetFormAsync(writer, resetFormId, cancellationToken);
            }

            await DashboardResponses.PatchToastAsync(writer, tone, message, title, cancellationToken);
        });
}

public sealed class ChangeProjectPlanEndpoint(DashboardTabScopes scopes, DashboardOptions options) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => AdminTabModel.Tab;

    protected override string ActionPath => AdminTabModel.ProjectPlanAction;

    protected override async ValueTask<DatastarResponse> ExecuteAsync(DashboardTabScope scope, DashboardForm form, WorkspaceView view, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var adminScope = scope with { ProjectId = options.PlatformProjectId };
        var outcome = await AdminTabViewModel.ChangeProjectPlanAsync(adminScope, options.PlatformProjectId, form, cancellationToken);
        return outcome switch
        {
            ConsoleRevealed revealed => Applied(adminScope, view, revealed.Reveal, revealed.ResetFormId, revealed.Tone, revealed.Message, revealed.Title),
            ConsoleApplied applied => Applied(adminScope, view, null, applied.ResetFormId, applied.Tone, applied.Message, applied.Title),
            ConsoleInvalid invalid => DashboardResponses.Toast(DashboardTones.Warn, invalid.Message, invalid.Title),
            ConsoleApiFailed failed => DashboardErrorMapper.Toast(failed.Failure),
            ConsoleRedirected redirected => DatastarResults.Redirect(redirected.Url),
        };
    }

    private DatastarResponse Applied(
        DashboardTabScope scope,
        WorkspaceView view,
        SecretReveal? reveal,
        string? resetFormId,
        string tone,
        string message,
        string title) =>
        DatastarResults.Stream(async (writer, cancellationToken) =>
        {
            await AdminRenderer.RenderAdminAsync(writer, scope, options, view, cancellationToken);
            if (reveal is not null)
            {
                await reveal.PatchAsync(writer, cancellationToken);
            }

            if (resetFormId is { Length: > 0 })
            {
                await DashboardResponses.ResetFormAsync(writer, resetFormId, cancellationToken);
            }

            await DashboardResponses.PatchToastAsync(writer, tone, message, title, cancellationToken);
        });
}
