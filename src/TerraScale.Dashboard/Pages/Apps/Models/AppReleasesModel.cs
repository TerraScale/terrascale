using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Apps.Models;

public sealed record AppTenantPinRow(
    string TenantId,
    string? TenantName,
    string? ExternalId,
    string Version,
    DateTimeOffset PinnedAt,
    int PinnedCount,
    int MaxPins);

public sealed record AppReleasesModel(
    string ProjectId,
    HostedReleaseAppInfo App,
    bool CanManage,
    DateTimeOffset Now,
    AppRolloutInfo? Rollout,
    HostedRollbackGuardInfo? RollbackGuard,
    DashboardError? RolloutError,
    AppReleaseMetrics? BaselineMetrics,
    AppReleaseMetrics? CandidateMetrics,
    IReadOnlyList<HostedPreviewInfo> Previews,
    DashboardError? PreviewsError,
    IReadOnlyList<AppTenantPinRow> Pins,
    bool MorePins,
    IReadOnlyList<TenantInfo> AvailableTenants,
    bool MoreTenants,
    string PinLookupTenantId,
    DashboardError? PinsError,
    bool AutoRollbackEnabled = true)
{
    public string PageUrl => AppsRoutes.AppUrl(ProjectId, App.Name, AppSection.Releases);

    public string RollbackUrl => AppsRoutes.ActionUrl(ProjectId, AppsRoutes.RollbackAction);

    public string PreviewPromoteUrl => AppsRoutes.ActionUrl(ProjectId, AppsRoutes.PreviewPromoteAction);

    public string PreviewDeleteUrl => AppsRoutes.ActionUrl(ProjectId, AppsRoutes.PreviewDeleteAction);

    public string RolloutStartUrl => AppsRoutes.ActionUrl(ProjectId, AppsRoutes.RolloutStartAction);

    public string RolloutUpdateUrl => AppsRoutes.ActionUrl(ProjectId, AppsRoutes.RolloutUpdateAction);

    public string RolloutFinishUrl => AppsRoutes.ActionUrl(ProjectId, AppsRoutes.RolloutFinishAction);

    public string RolloutAbortUrl => AppsRoutes.ActionUrl(ProjectId, AppsRoutes.RolloutAbortAction);

    public string PinSetUrl => AppsRoutes.ActionUrl(ProjectId, AppsRoutes.PinSetAction);

    public string PinDeleteUrl => AppsRoutes.ActionUrl(ProjectId, AppsRoutes.PinDeleteAction);

    public IReadOnlyList<HostedReleaseInfo> NonActiveReleases =>
        [.. App.Releases.Where(r => !string.Equals(r.Version, App.Version, StringComparison.Ordinal))];

    public string ConfirmActivate(HostedReleaseInfo release)
    {
        var newer = IsNewerThanActive(release);
        var action = newer ? "Activate" : "Roll back";
        var actionVerb = newer ? "Activating…" : "Rolling back…";
        return ConsoleActions.ConfirmSubmit(
            RollbackUrl,
            $"Before: {AppFormat.ShortVersion(App.Version)} (active now). After: {AppFormat.ShortVersion(release.Version)} ({AppFormat.ExactTime(release.CreatedAt)}, {DashboardFormat.Bytes(AppFormat.ReleaseSize(release))}). Traffic switches right away and you can switch back from this list.",
            $"{action} {App.Name}?",
            $"{action} to {AppFormat.ShortVersion(release.Version)}",
            danger: false,
            target: App.Name,
            targetKind: "App",
            busyLabel: actionVerb);
    }

    public string ConfirmPromotePreview(HostedPreviewInfo preview) =>
        ConsoleActions.ConfirmSubmit(
            PreviewPromoteUrl,
            $"Before: {AppFormat.ShortVersion(App.Version)} (live now). After: preview {preview.ShortVersion} becomes the live release for {App.Name}.",
            $"Promote preview to {App.Name}?",
            "Promote preview",
            danger: false,
            target: App.Name,
            targetKind: "App",
            busyLabel: "Promoting…");

    public string ConfirmDeletePreview(HostedPreviewInfo preview) =>
        ConsoleActions.ConfirmSubmit(
            PreviewDeleteUrl,
            $"Deletes preview {preview.ShortVersion} for {App.Name}. Its address stops answering right away.",
            "Delete this preview?",
            "Delete preview",
            danger: true,
            target: App.Name,
            targetKind: "App",
            busyLabel: "Deleting…");

    public string ConfirmFinishRollout(AppRolloutInfo rollout) =>
        ConsoleActions.ConfirmSubmit(
            RolloutFinishUrl,
            $"Before: {AppFormat.ShortVersion(rollout.BaselineVersion)} ({100 - rollout.Percentage}%) and {rollout.CandidateShortVersion} ({rollout.Percentage}%). After: {rollout.CandidateShortVersion} serves 100% of traffic for {App.Name}.",
            $"Finish rollout for {App.Name}?",
            "Send 100% to candidate",
            danger: false,
            target: App.Name,
            targetKind: "App",
            busyLabel: "Finishing rollout…");

    public string ConfirmAbortRollout(AppRolloutInfo rollout) =>
        ConsoleActions.ConfirmSubmit(
            RolloutAbortUrl,
            $"Before: {rollout.CandidateShortVersion} receives {rollout.Percentage}% of traffic. After: {AppFormat.ShortVersion(rollout.BaselineVersion)} serves 100% of traffic for {App.Name}.",
            $"Abort rollout for {App.Name}?",
            "Abort rollout",
            danger: true,
            target: App.Name,
            targetKind: "App",
            busyLabel: "Aborting rollout…");

    public string ConfirmReleasePin(AppTenantPinRow pin) =>
        ConsoleActions.ConfirmSubmit(
            PinDeleteUrl,
            $"Removes the pin for tenant {pin.TenantName ?? pin.TenantId} on {App.Name}. They will follow the active release ({AppFormat.ShortVersion(App.Version)}) and any gradual rollout.",
            "Release tenant to everyone?",
            "Release to everyone",
            danger: false,
            target: pin.TenantName ?? pin.TenantId,
            targetKind: "Tenant",
            busyLabel: "Releasing…");

    public bool IsNewerThanActive(HostedReleaseInfo release)
    {
        var active = AppsTabModel.ActiveRelease(App);
        return active is not null && release.CreatedAt > active.CreatedAt;
    }

    public bool IsOlderThanActive(HostedReleaseInfo release)
    {
        var active = AppsTabModel.ActiveRelease(App);
        return active is not null && release.CreatedAt < active.CreatedAt;
    }

    public HostedReleaseInfo? FindRelease(string version) =>
        App.Releases.FirstOrDefault(r => string.Equals(r.Version, version, StringComparison.Ordinal));
}
