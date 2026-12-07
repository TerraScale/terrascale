using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;

namespace TerraScale.Dashboard;

public static class DashboardRegistration
{
    extension(IServiceCollection services)
    {
        public IServiceCollection AddTerraScaleDashboard(DashboardOptions options)
        {
            services.AddTerraScaleUi(options);
            services.AddSingleton<DashboardLiveShare>();
            services.AddSingleton<DashboardLiveFeed>();
            services.AddSingleton<DashboardTabScopes>();
            services.AddSingleton<Pages.Account.ViewModels.AccountViewModel>();
            services.AddSingleton<Pages.Analytics.ViewModels.AnalyticsViewModel>();
            services.AddSingleton<Pages.Billing.ViewModels.BillingViewModel>();
            services.AddSingleton<Pages.Databases.ViewModels.DatabasesViewModel>();
            services.AddSingleton<Pages.Explorer.ViewModels.ExplorerViewModel>();
            services.AddSingleton<Pages.Files.ViewModels.FilesViewModel>();
            services.AddSingleton<Pages.Health.ViewModels.HealthViewModel>();
            services.AddSingleton<Pages.Keys.ViewModels.KeysViewModel>();
            services.AddSingleton<Pages.Projects.ViewModels.ProjectsViewModel>();
            services.AddSingleton<Pages.Shell.ViewModels.ShellViewModel>();
            services.AddSingleton<Pages.Team.ViewModels.TeamViewModel>();
            services.AddSingleton<Pages.Webhooks.ViewModels.WebhooksViewModel>();
            GeneratedEndpoints.AddTerraScaleEndpoints(services);
            return services;
        }
    }
}
