using TerraScale.Dashboard.Pages.Apps.Models;

namespace TerraScale.Dashboard.Pages.Apps.ViewModels;

internal static class AppOverviewViewModel
{
    internal static async ValueTask<AppOverviewModel> LoadAsync(
        TerraScaleClient client,
        string projectId,
        HostedReleaseAppInfo app,
        bool canManage,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var metricsTask = client.Apps.GetMetricsAsync(projectId, app.Name, "1h", null, cancellationToken);
        var routesTask = client.Apps.GetRoutesAsync(projectId, app.Name, cancellationToken);
        var triggersTask = client.Apps.GetTriggersAsync(projectId, app.Name, cancellationToken);
        var rolloutTask = client.Apps.GetRolloutAsync(projectId, app.Name, cancellationToken);
        var previewsTask = client.Apps.ListPreviewsAsync(projectId, app.Name, cancellationToken);

        await Task.WhenAll(metricsTask, routesTask, triggersTask, rolloutTask, previewsTask);

        AppMetricsTotals? hourTotals = null;
        DashboardError? metricsError = null;
        switch (await metricsTask)
        {
            case AppMetricsResponse metrics:
                hourTotals = metrics.Totals;
                break;
            case ApiFailure failure:
                metricsError = DashboardErrorMapper.Map(failure);
                break;
        }

        AppRolloutInfo? rollout = null;
        HostedRollbackGuardInfo? guard = null;
        switch (await rolloutTask)
        {
            case HostedAppRolloutStatus status:
                rollout = status.Rollout;
                guard = status.RollbackGuard;
                break;
            case ApiFailure:
                break;
        }

        var previewCount = await previewsTask switch
        {
            HostedPreviewList previews => previews.Items.Count,
            ApiFailure => 0,
        };

        var attention = new List<AppAttentionItem>();
        var releasesUrl = AppsRoutes.AppUrl(projectId, app.Name, AppSection.Releases);
        var routesUrl = AppsRoutes.AppUrl(projectId, app.Name, AppSection.Routes);
        var triggersUrl = AppsRoutes.AppUrl(projectId, app.Name, AppSection.Triggers);

        if (app.NeedsRedeploy)
        {
            attention.Add(new AppAttentionItem(
                DashboardTones.Warn,
                "AlertTriangle",
                "Rebuild required for the new app format",
                $"{app.Name} was deployed in the earlier C# format. It stays visible here, and you need to rebuild and redeploy it with the current CLI.",
                "Read the guide",
                AppsRoutes.LegacyDocsUrl));
        }

        if (guard is { TrippedAt: not null })
        {
            attention.Add(new AppAttentionItem(
                DashboardTones.Danger,
                "AlertCircle",
                "Automatic rollback was triggered",
                guard.TripReason is { Length: > 0 } reason
                    ? $"Version {AppFormat.ShortVersion(guard.TargetVersion)} was rolled back to {AppFormat.ShortVersion(guard.PreviousVersion)}. {reason}"
                    : $"Version {AppFormat.ShortVersion(guard.TargetVersion)} was rolled back to {AppFormat.ShortVersion(guard.PreviousVersion)} because errors rose.",
                "Inspect releases",
                releasesUrl));
        }

        if (rollout is not null)
        {
            attention.Add(new AppAttentionItem(
                DashboardTones.Info,
                "Activity",
                $"Gradual rollout in progress ({rollout.Percentage}%)",
                $"Candidate {rollout.CandidateShortVersion} is serving {rollout.Percentage}% of traffic alongside {AppFormat.ShortVersion(rollout.BaselineVersion)}.",
                "Manage rollout",
                releasesUrl));
        }

        if (await triggersTask is AppTriggersResponse triggers)
        {
            foreach (var cron in triggers.Crons)
            {
                if (cron.LastRun is { } run && IsFailedState(run.State))
                {
                    attention.Add(new AppAttentionItem(
                        DashboardTones.Danger,
                        "Zap",
                        $"Schedule \"{cron.Name}\" failed",
                        run.LastError is { Length: > 0 } err
                            ? $"Last run {AppFormat.RelativeTime(run.SlotAt, now)}: {err}"
                            : $"Last run {AppFormat.RelativeTime(run.SlotAt, now)} ended in state {run.State}.",
                        "View triggers",
                        triggersUrl));
                }
            }

            foreach (var queue in triggers.Queues)
            {
                if (!queue.DatabaseAvailable)
                {
                    attention.Add(new AppAttentionItem(
                        DashboardTones.Warn,
                        "AlertTriangle",
                        $"Queue \"{queue.Name}\" database unavailable",
                        $"Database {queue.Database} is not reachable for this trigger right now.",
                        "View triggers",
                        triggersUrl));
                }
                else if (queue.Dead > 0)
                {
                    attention.Add(new AppAttentionItem(
                        DashboardTones.Danger,
                        "AlertCircle",
                        $"Queue \"{queue.Name}\" has {DashboardFormat.Count(queue.Dead)} failed {(queue.Dead == 1 ? "message" : "messages")}",
                        "Review and retry failed messages from Triggers.",
                        "View triggers",
                        triggersUrl));
                }
            }
        }

        if (await routesTask is AppRoutesResponse routes)
        {
            foreach (var route in routes.Routes)
            {
                if (NeedsDomainCheck(route.State))
                {
                    attention.Add(new AppAttentionItem(
                        DashboardTones.Warn,
                        "Link",
                        $"Route {route.Host}{route.Path} needs a domain check",
                        route.Reason is { Length: > 0 } reason
                            ? reason
                            : $"Status is {route.State}. Check DNS records to bring this address online.",
                        "View routes",
                        routesUrl));
                }
            }
        }

        var activeRelease = AppsTabModel.ActiveRelease(app);
        var activeSince = activeRelease?.CreatedAt ?? (app.Version.Length > 0 ? app.UpdatedAt : null);

        return new AppOverviewModel(
            projectId,
            app,
            canManage,
            now,
            activeRelease,
            activeSince,
            hourTotals,
            metricsError,
            rollout,
            guard,
            previewCount,
            attention);
    }

    private static bool IsFailedState(string state) =>
        state.Contains("fail", StringComparison.OrdinalIgnoreCase)
        || state.Contains("error", StringComparison.OrdinalIgnoreCase)
        || state.Contains("dead", StringComparison.OrdinalIgnoreCase)
        || state.Contains("timeout", StringComparison.OrdinalIgnoreCase);

    private static bool NeedsDomainCheck(string state) =>
        state.Contains("pending", StringComparison.OrdinalIgnoreCase)
        || state.Contains("wait", StringComparison.OrdinalIgnoreCase)
        || state.Contains("unverified", StringComparison.OrdinalIgnoreCase)
        || state.Contains("conflict", StringComparison.OrdinalIgnoreCase)
        || state.Contains("error", StringComparison.OrdinalIgnoreCase)
        || state.Contains("fail", StringComparison.OrdinalIgnoreCase);
}
