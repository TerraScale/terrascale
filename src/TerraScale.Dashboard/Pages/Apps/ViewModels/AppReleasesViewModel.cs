using System.Globalization;
using TerraScale.Dashboard.Pages.Apps.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Apps.ViewModels;

internal static class AppReleasesViewModel
{
    private static ConsoleCommandOutcome ReleaseFailure(ApiFailure failure) =>
        failure is { StatusCode: 503, Code: "upgrade_in_progress" }
            ? new ConsoleInvalid("Upgrade in progress", "Deployments are paused during a server upgrade. Try again in a few minutes.")
            : new ConsoleApiFailed(failure);

    internal static async ValueTask<AppReleasesModel> LoadAsync(
        TerraScaleClient client,
        string projectId,
        HostedReleaseAppInfo app,
        bool canManage,
        WorkspaceView view,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var rolloutTask = client.Apps.GetRolloutAsync(projectId, app.Name, cancellationToken);
        var previewsTask = client.Apps.ListPreviewsAsync(projectId, app.Name, cancellationToken);
        var metricsTask = client.Apps.GetMetricsAsync(projectId, app.Name, "1h", null, cancellationToken);
        var pinsTask = client.Apps.ListPinsAsync(projectId, app.Name, limit: 200, cancellationToken: cancellationToken);
        var tenantsTask = client.Tenancy(projectId).ListTenantsAsync(new TenantDirectoryQuery(Limit: 50), cancellationToken);

        await Task.WhenAll(rolloutTask, previewsTask, metricsTask, pinsTask, tenantsTask);

        AppRolloutInfo? rollout = null;
        HostedRollbackGuardInfo? guard = null;
        DashboardError? rolloutError = null;
        switch (await rolloutTask)
        {
            case HostedAppRolloutStatus status:
                rollout = status.Rollout;
                guard = status.RollbackGuard;
                break;
            case ApiFailure failure:
                rolloutError = DashboardErrorMapper.Map(failure);
                break;
        }

        IReadOnlyList<HostedPreviewInfo> previews = [];
        DashboardError? previewsError = null;
        switch (await previewsTask)
        {
            case HostedPreviewList list:
                previews = list.Items;
                break;
            case ApiFailure failure:
                previewsError = DashboardErrorMapper.Map(failure);
                break;
        }

        AppReleaseMetrics? baselineMetrics = null;
        AppReleaseMetrics? candidateMetrics = null;
        if (rollout is not null && await metricsTask is AppMetricsResponse metrics)
        {
            baselineMetrics = metrics.ByRelease.FirstOrDefault(m => string.Equals(m.Version, rollout.BaselineVersion, StringComparison.Ordinal));
            candidateMetrics = metrics.ByRelease.FirstOrDefault(m => string.Equals(m.Version, rollout.CandidateVersion, StringComparison.Ordinal));
        }

        IReadOnlyList<TenantInfo> tenants = [];
        var moreTenants = false;
        switch (await tenantsTask)
        {
            case TenantListResponse list:
                tenants = list.Items;
                moreTenants = list.NextCursor is { Length: > 0 };
                break;
            case ApiFailure:
                break;
        }

        var lookupTenant = view[AppsRoutes.TenantQuery].Trim();
        var pins = new List<AppTenantPinRow>();
        var morePins = false;
        DashboardError? pinsError = null;
        switch (await pinsTask)
        {
            case AppPinListResponse list:
                morePins = list.NextCursor is { Length: > 0 };
                foreach (var pin in list.Items)
                {
                    pins.Add(new AppTenantPinRow(pin.TenantId, pin.Name, pin.ExternalId, pin.Version, pin.PinnedAt, list.PinnedCount, list.MaxPins));
                }
                break;
            case ApiFailure failure:
                pinsError = DashboardErrorMapper.Map(failure);
                break;
        }

        var orderedPins = pins
            .OrderByDescending(static p => p.PinnedAt)
            .ThenBy(static p => p.TenantId, StringComparer.Ordinal)
            .ToArray();

        return new AppReleasesModel(
            projectId,
            app,
            canManage,
            now,
            rollout,
            guard,
            rolloutError,
            baselineMetrics,
            candidateMetrics,
            previews,
            previewsError,
            orderedPins,
            morePins,
            tenants,
            moreTenants,
            lookupTenant,
            pinsError);
    }

    internal static async ValueTask<ConsoleCommandOutcome> RollbackAsync(
        TerraScaleClient client,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken)
    {
        var name = form["app"];
        var version = form["version"];
        var expected = form["expectedVersion"];
        if (!AppsRoutes.IsValidName(name) || !AppsRoutes.IsValidVersion(version) || expected.Length == 0 || version == expected)
        {
            return new ConsoleInvalid("Choose another release", "Refresh Releases and select a release that is not active right now.");
        }

        return await client.Apps.RollbackAsync(projectId, name, new RollbackAppRequest(version, expected), cancellationToken) switch
        {
            HostedReleaseAppInfo app => new ConsoleApplied(
                null,
                DashboardTones.Ok,
                $"{app.Name} now runs {AppFormat.ShortVersion(app.Version)} (replaced {AppFormat.ShortVersion(expected)}).",
                "Release activated"),
            ApiFailure failure when WorkspaceResponses.IsConflict(failure) =>
                new ConsoleInvalid("The active release changed", "Refresh Releases and review the latest version before switching."),
            ApiFailure failure => ReleaseFailure(failure),
        };
    }

    internal static async ValueTask<ConsoleCommandOutcome> PromotePreviewAsync(
        TerraScaleClient client,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken)
    {
        var name = form["app"];
        var version = form["version"];
        var expected = form["expectedVersion"];
        if (!AppsRoutes.IsValidName(name) || !AppsRoutes.IsValidVersion(version))
        {
            return new ConsoleInvalid("Choose a preview", "Refresh Releases and select a preview to promote.");
        }

        var request = new PromoteAppPreviewRequest(expected.Length > 0 ? expected : null, Key: form["key"] is { Length: > 0 } key ? key : null);
        return await client.Apps.PromotePreviewAsync(projectId, name, version, request, cancellationToken) switch
        {
            HostedRolloutAppInfo app => new ConsoleApplied(
                null,
                DashboardTones.Ok,
                $"Preview promoted. {app.Name} now runs {AppFormat.ShortVersion(app.Version)}.",
                "Preview promoted"),
            ApiFailure failure when WorkspaceResponses.IsConflict(failure) =>
                new ConsoleInvalid("The active release changed", "Refresh Releases and try promoting again."),
            ApiFailure failure => ReleaseFailure(failure),
        };
    }

    internal static async ValueTask<ConsoleCommandOutcome> DeletePreviewAsync(
        TerraScaleClient client,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken)
    {
        var name = form["app"];
        var version = form["version"];
        if (!AppsRoutes.IsValidName(name) || !AppsRoutes.IsValidVersion(version))
        {
            return new ConsoleInvalid("Choose a preview", "Refresh Releases and select a preview to delete.");
        }

        return await (form["key"] is { Length: > 0 } key
            ? client.Apps.DeletePreviewByKeyAsync(projectId, name, key, cancellationToken)
            : client.Apps.DeletePreviewAsync(projectId, name, version, cancellationToken)) switch
        {
            DeletedAppPreviewResponse deleted => new ConsoleApplied(
                null,
                DashboardTones.Ok,
                $"Preview {deleted.ShortVersion} for {name} was deleted.",
                "Preview deleted"),
            ApiFailure failure => ReleaseFailure(failure),
        };
    }

    internal static async ValueTask<ConsoleCommandOutcome> StartRolloutAsync(
        TerraScaleClient client,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken)
    {
        var name = form["app"];
        var version = form["version"];
        var expected = form["expectedVersion"];
        if (!AppsRoutes.IsValidName(name) || !AppsRoutes.IsValidVersion(version))
        {
            return new ConsoleInvalid("Choose a candidate release", "Pick a non-active release to start a gradual rollout.");
        }

        if (!int.TryParse(form["percentage"], NumberStyles.None, CultureInfo.InvariantCulture, out var pct) || pct is < 1 or > 99)
        {
            return new ConsoleInvalid("Check the percentage", "Enter a whole number between 1 and 99.");
        }

        var request = new StartAppRolloutRequest(pct, Version: version, ExpectedVersion: expected.Length > 0 ? expected : null);
        return await client.Apps.StartRolloutAsync(projectId, name, request, cancellationToken) switch
        {
            HostedAppRolloutStatus status => new ConsoleApplied(
                null,
                DashboardTones.Ok,
                $"{status.Name} now sends {pct}% of traffic to {AppFormat.ShortVersion(version)}.",
                "Gradual rollout started"),
            ApiFailure failure when WorkspaceResponses.IsConflict(failure) =>
                new ConsoleInvalid("Rollout changed", "Refresh Releases to see the current rollout state."),
            ApiFailure failure => ReleaseFailure(failure),
        };
    }

    internal static async ValueTask<ConsoleCommandOutcome> UpdateRolloutAsync(
        TerraScaleClient client,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken)
    {
        var name = form["app"];
        var candidate = form["candidateVersion"];
        if (!AppsRoutes.IsValidName(name))
        {
            return new ConsoleInvalid("Missing app", "Refresh Releases and try again.");
        }

        if (!int.TryParse(form["percentage"], NumberStyles.None, CultureInfo.InvariantCulture, out var pct) || pct is < 1 or > 99)
        {
            return new ConsoleInvalid("Check the percentage", "Enter a whole number between 1 and 99.");
        }

        var request = new UpdateAppRolloutRequest(pct, candidate.Length > 0 ? candidate : null);
        return await client.Apps.UpdateRolloutAsync(projectId, name, request, cancellationToken) switch
        {
            HostedAppRolloutStatus status => new ConsoleApplied(
                null,
                DashboardTones.Ok,
                $"{status.Name} rollout updated to {pct}%.",
                "Rollout updated"),
            ApiFailure failure when WorkspaceResponses.IsConflict(failure) =>
                new ConsoleInvalid("Rollout changed", "Refresh Releases and review the active rollout."),
            ApiFailure failure => ReleaseFailure(failure),
        };
    }

    internal static async ValueTask<ConsoleCommandOutcome> FinishRolloutAsync(
        TerraScaleClient client,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken)
    {
        var name = form["app"];
        var candidate = form["candidateVersion"];
        if (!AppsRoutes.IsValidName(name))
        {
            return new ConsoleInvalid("Missing app", "Refresh Releases and try again.");
        }

        var request = new FinishAppRolloutRequest(candidate.Length > 0 ? candidate : null);
        return await client.Apps.FinishRolloutAsync(projectId, name, request, cancellationToken) switch
        {
            HostedRolloutAppInfo app => new ConsoleApplied(
                null,
                DashboardTones.Ok,
                $"{app.Name} now serves 100% of traffic on {AppFormat.ShortVersion(app.Version)}.",
                "Rollout finished"),
            ApiFailure failure => ReleaseFailure(failure),
        };
    }

    internal static async ValueTask<ConsoleCommandOutcome> AbortRolloutAsync(
        TerraScaleClient client,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken)
    {
        var name = form["app"];
        var candidate = form["candidateVersion"];
        if (!AppsRoutes.IsValidName(name))
        {
            return new ConsoleInvalid("Missing app", "Refresh Releases and try again.");
        }

        var request = new AbortAppRolloutRequest(candidate.Length > 0 ? candidate : null);
        return await client.Apps.AbortRolloutAsync(projectId, name, request, cancellationToken) switch
        {
            HostedRolloutAppInfo app => new ConsoleApplied(
                null,
                DashboardTones.Ok,
                $"Rollout aborted. {app.Name} serves 100% of traffic on {AppFormat.ShortVersion(app.Version)}.",
                "Rollout aborted"),
            ApiFailure failure => ReleaseFailure(failure),
        };
    }

    internal static async ValueTask<ConsoleCommandOutcome> SetPinAsync(
        TerraScaleClient client,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken)
    {
        var name = form["app"];
        var tenantId = form["tenantId"].Trim();
        var version = form["version"];
        if (!AppsRoutes.IsValidName(name))
        {
            return new ConsoleInvalid("Missing app", "Refresh Releases and try again.");
        }

        if (!AppFormat.IsValidTenantId(tenantId))
        {
            return new ConsoleInvalid("Check the tenant ID", "Choose a tenant or enter a valid tenant ID.");
        }

        if (!AppsRoutes.IsValidVersion(version))
        {
            return new ConsoleInvalid("Choose a release", "Select a release version to pin this tenant to.");
        }

        return await client.Apps.SetPinAsync(projectId, name, tenantId, version, reason: null, cancellationToken) switch
        {
            AppPinInfo pin => new ConsoleApplied(
                null,
                DashboardTones.Ok,
                $"Pinned tenant {pin.TenantId} to {AppFormat.ShortVersion(pin.Version)}.",
                "Tenant pinned"),
            ApiFailure failure => ReleaseFailure(failure),
        };
    }

    internal static async ValueTask<ConsoleCommandOutcome> DeletePinAsync(
        TerraScaleClient client,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken)
    {
        var name = form["app"];
        var tenantId = form["tenantId"].Trim();
        if (!AppsRoutes.IsValidName(name) || !AppFormat.IsValidTenantId(tenantId))
        {
            return new ConsoleInvalid("Choose a pinned tenant", "Refresh Releases and try again.");
        }

        return await client.Apps.DeletePinAsync(projectId, name, tenantId, cancellationToken) switch
        {
            DeletedAppPinResponse => new ConsoleApplied(
                null,
                DashboardTones.Ok,
                $"Tenant {tenantId} now follows the active release for everyone.",
                "Pin removed"),
            ApiFailure failure => ReleaseFailure(failure),
        };
    }

    internal static async ValueTask<ConsoleCommandOutcome> SetAutoRollbackAsync(
        TerraScaleClient client,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken)
    {
        var name = form["app"];
        var expected = form["expectedVersion"];
        if (!AppsRoutes.IsValidName(name))
        {
            return new ConsoleInvalid("Missing app", "Refresh Settings and try again.");
        }

        if (!int.TryParse(form["windowSeconds"], NumberStyles.None, CultureInfo.InvariantCulture, out var windowSeconds) || windowSeconds is < 30 or > 3600)
        {
            return new ConsoleInvalid("Check the window", "Enter between 30 and 3600 seconds.");
        }

        if (!int.TryParse(form["minRequests"], NumberStyles.None, CultureInfo.InvariantCulture, out var minRequests) || minRequests is < 1 or > 100000)
        {
            return new ConsoleInvalid("Check minimum requests", "Enter between 1 and 100000 requests.");
        }

        if (!double.TryParse(form["maxErrorDeltaPercent"], NumberStyles.Float, CultureInfo.InvariantCulture, out var maxDeltaPct) || maxDeltaPct is <= 0 or > 100)
        {
            return new ConsoleInvalid("Check error threshold", "Enter a percentage greater than 0 and up to 100.");
        }

        var request = new ArmAutoRollbackRequest(
            ExpectedVersion: expected.Length > 0 ? expected : null,
            Policy: new AppAutoRollbackConfig(
                Enabled: true,
                WindowSeconds: windowSeconds,
                MinRequests: minRequests,
                MaxErrorRateDelta: maxDeltaPct / 100d));

        return await client.Apps.SetAutoRollbackAsync(projectId, name, request, cancellationToken) switch
        {
            HostedAutoRollbackStatus => new ConsoleApplied(null, DashboardTones.Ok, $"Automatic rollback armed for {name}.", "Protection enabled"),
            ApiFailure failure => ReleaseFailure(failure),
        };
    }

    internal static async ValueTask<ConsoleCommandOutcome> DisableAutoRollbackAsync(
        TerraScaleClient client,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken)
    {
        var name = form["app"];
        if (!AppsRoutes.IsValidName(name))
        {
            return new ConsoleInvalid("Missing app", "Refresh Settings and try again.");
        }

        return await client.Apps.DisableAutoRollbackAsync(projectId, name, cancellationToken) switch
        {
            HostedAutoRollbackStatus => new ConsoleApplied(null, DashboardTones.Ok, $"Automatic rollback disabled for {name}.", "Protection disabled"),
            ApiFailure failure => ReleaseFailure(failure),
        };
    }
}
