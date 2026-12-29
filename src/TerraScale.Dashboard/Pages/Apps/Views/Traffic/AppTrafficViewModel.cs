using System.Text.Json;
using System.Globalization;
using TerraScale.Dashboard.Pages.Apps.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Apps.Views.Traffic;

public sealed class AppTrafficSectionProvider : IAppSectionProvider
{
    public AppSection Section => AppSection.Traffic;

    public async ValueTask<AppSectionRender> LoadAsync(AppSectionContext context, CancellationToken cancellationToken)
    {
        var model = await AppTrafficViewModel.LoadAsync(context, cancellationToken);
        return new AppSectionRender(
            typeof(AppTrafficView),
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [nameof(AppTrafficView.Model)] = model,
            });
    }
}

public static class AppTrafficViewModel
{
    public static async ValueTask<AppTrafficModel> LoadAsync(AppSectionContext context, CancellationToken cancellationToken)
    {
        var range = AppTrafficRoutes.ParseRange(context.View[AppTrafficRoutes.RangeQuery]);
        var release = AppTrafficRoutes.ParseRelease(context.View[AppTrafficRoutes.ReleaseQuery]);
        var metricsTask = context.Client.Apps.GetMetricsAsync(context.ProjectId, context.App.Name, range, release, cancellationToken);
        var alertsTask = context.Client.Apps.GetAlertsAsync(context.ProjectId, context.App.Name, cancellationToken);
        await Task.WhenAll(metricsTask, alertsTask);

        AppMetricsResponse? metrics = null;
        DashboardError? metricsError = null;
        switch (await metricsTask)
        {
            case AppMetricsResponse response:
                metrics = response;
                break;
            case ApiFailure failure:
                metricsError = DashboardErrorMapper.Map(failure);
                break;
        }

        var alerts = await alertsTask switch
        {
            AppAlertRuleResponse rule => AppAlertsModel.FromRule(
                context.ProjectId,
                context.App.Name,
                context.PageUrl,
                context.CanManage,
                context.Now,
                rule),
            ApiFailure failure => new AppAlertsModel(
                context.ProjectId,
                context.App.Name,
                context.PageUrl,
                context.CanManage,
                context.Now,
                Error: DashboardErrorMapper.Map(failure)),
        };

        var retryUrl = AppsRoutes.AppUrl(
            context.ProjectId,
            context.App.Name,
            AppSection.Traffic,
            (AppTrafficRoutes.RangeQuery, range),
            (AppTrafficRoutes.ReleaseQuery, release));

        return new AppTrafficModel(
            context.ProjectId,
            context.App.Name,
            context.App.Version,
            range,
            release,
            context.CanManage,
            context.Now,
            context.PageUrl,
            retryUrl,
            metrics,
            alerts,
            metricsError)
        {
            LongLived = IsLongLived(context.App.Releases.FirstOrDefault(r => r.Version == context.App.Version)?.Manifest),
        };
    }

    private static bool IsLongLived(JsonElement? manifest)
    {
        if (manifest is not { ValueKind: JsonValueKind.Object } value || !value.TryGetProperty("instances", out var instances))
        {
            return false;
        }

        if (instances.ValueKind == JsonValueKind.Object)
        {
            return instances.TryGetProperty("mode", out var mode) && mode.ValueKind == JsonValueKind.String && mode.ValueEquals("long-lived"u8);
        }

        return instances.ValueKind == JsonValueKind.String && instances.ValueEquals("long-lived"u8);
    }

    public static async ValueTask<ConsoleCommandOutcome> SaveAlertsAsync(
        TerraScaleClient client,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken)
    {
        var app = form["app"];
        if (!AppsRoutes.IsValidName(app))
        {
            return new ConsoleInvalid("Invalid app", "Refresh Traffic and pick a valid app.");
        }

        if (!double.TryParse(form["errorRatePercent"], NumberStyles.Float, CultureInfo.InvariantCulture, out var errorRatePct)
            || !double.IsFinite(errorRatePct)
            || errorRatePct <= 0
            || errorRatePct > 100)
        {
            return new ConsoleInvalid("Check error rate threshold", "Enter a percentage greater than 0 and at most 100.");
        }

        if (!double.TryParse(form["p95DurationMsLimit"], NumberStyles.Float, CultureInfo.InvariantCulture, out var p95Limit)
            || !double.IsFinite(p95Limit)
            || p95Limit <= 0
            || p95Limit > 600_000)
        {
            return new ConsoleInvalid("Check p95 limit", "Enter a response time between 1 and 600,000 ms.");
        }

        if (!long.TryParse(form["minRequests"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var minRequests)
            || minRequests is < 1 or > 1_000_000)
        {
            return new ConsoleInvalid("Check minimum requests", "Enter a whole number between 1 and 1,000,000.");
        }

        if (!int.TryParse(form["sustainedMinutes"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var sustainedMinutes)
            || sustainedMinutes is < 1 or > 60)
        {
            return new ConsoleInvalid("Check sustained window", "Enter a whole number of minutes between 1 and 60.");
        }

        if (!int.TryParse(form["recoveryMinutes"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var recoveryMinutes)
            || recoveryMinutes is < 1 or > 60)
        {
            return new ConsoleInvalid("Check recovery window", "Enter a whole number of minutes between 1 and 60.");
        }

        var request = new PutAppAlertRuleRequest(
            Enabled: IsChecked(form["enabled"]),
            ErrorRateLimit: errorRatePct / 100d,
            P95DurationMsLimit: p95Limit,
            MinRequests: minRequests,
            SustainedMinutes: sustainedMinutes,
            RecoveryMinutes: recoveryMinutes,
            DeadLetterEnabled: IsChecked(form["deadLetterEnabled"]),
            EmailEnabled: IsChecked(form["emailEnabled"]),
            WebhookEnabled: IsChecked(form["webhookEnabled"]));

        return await client.Apps.UpdateAlertsAsync(projectId, app, request, cancellationToken) switch
        {
            AppAlertRuleResponse saved => new ConsoleApplied(
                null,
                DashboardTones.Ok,
                saved.Enabled
                    ? $"Alert rules saved for {app}. Alerts are active."
                    : $"Alert rules saved for {app}. Alerts remain off.",
                "Alerts updated"),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    private static bool IsChecked(string value) =>
        string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
        || string.Equals(value, "on", StringComparison.OrdinalIgnoreCase)
        || string.Equals(value, "1", StringComparison.Ordinal);
}
