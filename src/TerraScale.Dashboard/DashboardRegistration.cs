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
            services.AddSingleton<Pages.Audit.ViewModels.AuditViewModel>();
            services.AddSingleton<Pages.Billing.ViewModels.BillingViewModel>();
            services.AddSingleton<Pages.Databases.ViewModels.DatabasesViewModel>();
            services.AddSingleton<Pages.Explorer.ViewModels.ExplorerViewModel>();
            services.AddSingleton<Pages.Files.ViewModels.FilesViewModel>();
            services.AddSingleton<Pages.Queues.ViewModels.QueuesViewModel>();
            services.AddSingleton<Pages.Channels.ViewModels.ChannelsViewModel>();
            services.AddSingleton<Pages.Keys.ViewModels.KeysViewModel>();
            services.AddSingleton<Pages.Projects.ViewModels.ProjectsViewModel>();
            services.AddSingleton<Pages.Setup.ViewModels.SetupViewModel>();
            services.AddSingleton<Pages.Shell.ViewModels.ShellViewModel>();
            services.AddSingleton<Pages.Team.ViewModels.TeamViewModel>();
            services.AddSingleton<Pages.Usage.ViewModels.UsageViewModel>();
            services.AddSingleton<Pages.Webhooks.ViewModels.WebhooksViewModel>();
            services.AddSingleton<Pages.Apps.Models.IAppSectionProvider, Pages.Apps.Endpoints.AppRoutesSectionProvider>();
            services.AddSingleton<Pages.Apps.Models.IAppSectionProvider, Pages.Apps.Endpoints.AppTriggersSectionProvider>();
            services.AddSingleton<Pages.Apps.Models.IAppSectionProvider, Pages.Apps.Endpoints.AppSecretsSectionProvider>();
            services.AddSingleton<Pages.Apps.Models.IAppSectionProvider, Pages.Apps.Views.Traffic.AppTrafficSectionProvider>();
            services.AddSingleton<Pages.Apps.Models.IAppSectionProvider, Pages.Apps.Views.Logs.AppLogsSectionProvider>();
            services.AddSingleton<Pages.Apps.Models.IAppSectionProvider, Pages.Apps.Views.Assets.AppAssetsSectionProvider>();
            services.AddSingleton<Pages.Apps.Models.IAppSectionProvider, Pages.Apps.Views.Issues.AppIssuesSectionProvider>();
            services.AddSingleton<Pages.Apps.Models.IAppSectionProvider, Pages.Apps.Views.Analytics.AppAnalyticsSectionProvider>();
            services.AddSingleton<Pages.Apps.Models.IAppSectionProvider, Pages.Apps.Views.Traces.AppTracesSectionProvider>();
            services.AddSingleton<Pages.Apps.Models.IAppListPanelProvider, Pages.Apps.Views.Issues.ProjectIssuesPanelProvider>();
            services.AddSingleton<Pages.Apps.Models.IAppListPanelProvider, Pages.Apps.Views.Assets.SharedAssetBundlesPanelProvider>();
            services.AddSingleton<Pages.Apps.Models.IAppListPanelProvider, Pages.Apps.Views.Traffic.AppRegistryPanelProvider>();
            services.AddSingleton<WorkspaceTabRenderer>();
            GeneratedEndpoints.AddTerraScaleEndpoints(services);
            services.AddFrame<Pages.Overview.Endpoints.OverviewTabEndpoint>(DashboardTabs.DefaultKey);
            services.AddFrame<Pages.Projects.Endpoints.ProjectsStreamEndpoint>(DashboardTabs.ProjectsKey);
            services.AddFrame<Pages.Databases.Endpoints.DatabasesStreamEndpoint>(DashboardTabs.DatabasesKey);
            services.AddFrame<Pages.Explorer.Endpoints.ExplorerStreamEndpoint>("explorer");
            services.AddFrame<Pages.Files.Endpoints.FilesStreamEndpoint>("files");
            services.AddFrame<Pages.Queues.Endpoints.QueuesStreamEndpoint>(DashboardTabs.QueuesKey);
            services.AddFrame<Pages.Channels.Endpoints.ChannelsStreamEndpoint>(DashboardTabs.ChannelsKey);
            services.AddFrame<Pages.Admin.Endpoints.AdminTabEndpoint>(DashboardTabs.AdminKey);
            services.AddFrame<Pages.Apps.Endpoints.AppsTabEndpoint>("apps");
            services.AddFrame<Pages.Containers.Endpoints.ContainersTabEndpoint>("containers");
            services.AddFrame<Pages.Webhooks.Endpoints.WebhooksStreamEndpoint>("webhooks");
            services.AddFrame<Pages.Auth.Endpoints.AuthStreamEndpoint>(DashboardTabs.Auth);
            services.AddFrame<Pages.Keys.Endpoints.KeysStreamEndpoint>("keys");
            services.AddFrame<Pages.Team.Endpoints.TeamStreamEndpoint>(DashboardTabs.Team);
            services.AddFrame<Pages.Audit.Endpoints.AuditStreamEndpoint>(DashboardTabs.Audit);
            services.AddFrame<Pages.Analytics.Endpoints.AnalyticsStreamEndpoint>(DashboardTabs.MetricsKey);
            services.AddFrame<Pages.Usage.Endpoints.UsageStreamEndpoint>(DashboardTabs.UsageKey);
            services.AddFrame<Pages.Billing.Endpoints.BillingStreamEndpoint>(DashboardTabs.BillingKey);
            services.AddFrame<Pages.Health.Endpoints.HealthStreamEndpoint>("health");
            services.AddFrame<Pages.Account.Endpoints.AccountTabEndpoint>("account");
            services.AddFrame<Pages.Setup.Endpoints.SetupTabEndpoint>(DashboardTabs.SetupKey);
            return services;
        }

        private void AddFrame<TEndpoint>(string key) where TEndpoint : class, IWorkspaceFrame
        {
            services.AddKeyedTransient<IWorkspaceFrame>(key, static (provider, _) => provider.GetRequiredService<TEndpoint>());
        }
    }
}
