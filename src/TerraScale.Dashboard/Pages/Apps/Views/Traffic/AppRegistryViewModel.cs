using TerraScale.Dashboard.Pages.Apps.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Apps.Views.Traffic;

public sealed class AppRegistryPanelProvider : IAppListPanelProvider
{
    public AppsListPanel Panel => AppsListPanel.Registry;

    public async ValueTask<AppSectionRender> LoadAsync(AppListPanelContext context, CancellationToken cancellationToken)
    {
        var model = await AppRegistryViewModel.LoadAsync(context, cancellationToken);
        return new AppSectionRender(
            typeof(AppRegistryView),
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [nameof(AppRegistryView.Model)] = model,
            });
    }
}

public static class AppRegistryViewModel
{
    public static async ValueTask<AppRegistryModel> LoadAsync(AppListPanelContext context, CancellationToken cancellationToken)
    {
        var selectedTenant = context.View[AppsRoutes.TenantQuery];
        var tenantFilter = AppFormat.IsValidTenantId(selectedTenant) ? selectedTenant : null;

        var registryTask = context.Client.Apps.GetRegistryAsync(context.ProjectId, tenant: tenantFilter, cancellationToken: cancellationToken);
        var tenantsTask = context.Client.Tenancy(context.ProjectId).ListTenantsAsync(new TenantDirectoryQuery(Limit: 100), cancellationToken);
        await Task.WhenAll(registryTask, tenantsTask);

        IReadOnlyList<TenantInfo> tenants = await tenantsTask switch
        {
            TenantListResponse list => list.Items,
            ApiFailure => [],
        };

        return await registryTask switch
        {
            AppRegistryResponse response => new AppRegistryModel(
                context.ProjectId,
                context.PageUrl,
                context.Now,
                tenantFilter,
                tenants,
                response),
            ApiFailure failure => new AppRegistryModel(
                context.ProjectId,
                context.PageUrl,
                context.Now,
                tenantFilter,
                tenants,
                null,
                DashboardErrorMapper.Map(failure)),
        };
    }
}
