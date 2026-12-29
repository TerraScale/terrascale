using TerraScale.Dashboard.Pages.Apps.Models;
using TerraScale.Dashboard.Pages.Apps.ViewModels;
using TerraScale.Dashboard.Pages.Apps.Views.Secrets;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Apps.Endpoints;

public sealed class AppSecretsSectionProvider : IAppSectionProvider
{
    public AppSection Section => AppSection.Secrets;

    public async ValueTask<AppSectionRender> LoadAsync(AppSectionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var model = await AppSecretsViewModel.LoadForSectionAsync(context, cancellationToken);
        return new AppSectionRender(
            typeof(AppSecretsView),
            DashboardResponses.Parameters((nameof(AppSecretsView.Model), model)));
    }
}

public sealed class SaveAppSecretActionEndpoint(
    DashboardTabScopes scopes,
    DashboardOptions options,
    TimeProvider timeProvider,
    IEnumerable<IAppSectionProvider> sectionProviders,
    IEnumerable<IAppListPanelProvider> panelProviders)
    : AppsCommandEndpoint(scopes, options, timeProvider, sectionProviders, panelProviders)
{
    protected override string ActionPath => AppSecretsViewModelData.SaveAction;

    protected override async ValueTask<ConsoleCommandOutcome> CommandAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        IFormFile? certificateFile = null;
        IFormFile? pemFile = null;
        if (HttpContext.Request.HasFormContentType)
        {
            var multipart = await HttpContext.Request.ReadFormAsync(cancellationToken);
            certificateFile = multipart.Files.GetFile("certificate");
            pemFile = multipart.Files.GetFile("pemFile");
        }

        return await AppSecretsViewModel.SaveSecretAsync(
            scope.Client,
            projectId,
            form,
            certificateFile,
            pemFile,
            cancellationToken);
    }
}

public sealed class DeleteAppSecretActionEndpoint(
    DashboardTabScopes scopes,
    DashboardOptions options,
    TimeProvider timeProvider,
    IEnumerable<IAppSectionProvider> sectionProviders,
    IEnumerable<IAppListPanelProvider> panelProviders)
    : AppsCommandEndpoint(scopes, options, timeProvider, sectionProviders, panelProviders)
{
    protected override string ActionPath => AppSecretsViewModelData.DeleteAction;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        return AppSecretsViewModel.DeleteSecretAsync(scope.Client, projectId, form, cancellationToken);
    }

    protected override async ValueTask RenderTabAsync(
        DatastarWriter writer,
        DashboardTabScope scope,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        await writer.ExecuteScriptAsync("document.querySelectorAll('dialog.confirm-dialog[open]').forEach(d => d.close());", autoRemove: true, cancellationToken);
        await base.RenderTabAsync(writer, scope, view, cancellationToken);
    }
}

public sealed class AppSecretsFragmentEndpoint(DashboardTabScopes scopes, DashboardOptions options, TimeProvider timeProvider)
    : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Get($"/app/_/{AppsRoutes.Tab}/{AppSecretsViewModelData.FragmentAction}");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        var appName = DashboardUrls.Query(HttpContext, "app");
        return scopes.RespondAsync(
            HttpContext,
            AppsRoutes.Tab,
            scope => ValueTask.FromResult(DatastarResults.Stream(async (writer, ct) =>
            {
                if (scope.ProjectId is not { Length: > 0 } projectId)
                {
                    await ConsoleActions.PatchNoProjectAsync(writer, scope.Tab, ct);
                    return;
                }

                var model = await AppSecretsViewModel.LoadAsync(
                    scope.Client,
                    projectId,
                    scope.InitialProject,
                    appName.Trim(),
                    options.HostingEnabled && scope.User.Products.Apps,
                    timeProvider,
                    cancellationToken: ct);
                await writer.PatchComponentAsync<AppSecretsView>(
                    DashboardResponses.Parameters((nameof(AppSecretsView.Model), model)),
                    $"#{AppSecretsViewModelData.SectionId}",
                    DatastarPatchMode.Outer,
                    ct);
                await DashboardResponses.TabLoadedAsync(writer, ct);
            })),
            cancellationToken);
    }
}
