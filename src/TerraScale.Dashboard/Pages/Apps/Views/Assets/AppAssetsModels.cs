using TerraScale.Dashboard.Pages.Apps.Models;
using TerraScale.Dashboard.Pages.Apps.Views.Traffic;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Apps.Views.Assets;

public static class AppAssetsRoutes
{
    public const string PrefixQuery = "prefix";
    public const string CursorQuery = "cursor";
    public const string BundleQuery = "bundle";
    public const string BundleVersionQuery = "bundleVersion";
    public const string BundleCursorQuery = "bundleCursor";
    public const string RollbackBundleAction = "asset-bundle-rollback";
    public const int DefaultLimit = 100;
}

public sealed record AppMountedBundleRef(
    string Bundle,
    string Path,
    SharedAssetBundleInfo? Info);

public sealed record AppAssetsModel(
    string ProjectId,
    string AppName,
    string ActiveVersion,
    string? SelectedVersion,
    string? Prefix,
    string? Cursor,
    bool CanManage,
    DateTimeOffset Now,
    string PageUrl,
    AppAssetListResponse? Assets,
    IReadOnlyList<AppMountedBundleRef> MountedBundles,
    IReadOnlyList<HostedReleaseInfo> Releases,
    DashboardError? Error = null,
    DashboardError? BundlesError = null)
{
    public string FilterUrl(string? version, string? prefix, string? cursor = null) =>
        AppsRoutes.AppUrl(
            ProjectId,
            AppName,
            AppSection.Assets,
            (AppsRoutes.VersionQuery, version),
            (AppAssetsRoutes.PrefixQuery, prefix),
            (AppAssetsRoutes.CursorQuery, cursor));

    public string RetryUrl => FilterUrl(SelectedVersion, Prefix, Cursor);

    public string BundlesPanelUrl => AppsRoutes.ListUrl(ProjectId, AppsListPanel.Bundles);

    public string BundleDetailUrl(string bundle) =>
        AppDisplayFormat.AppendQuery(BundlesPanelUrl, (AppAssetsRoutes.BundleQuery, bundle));

    public long PageBytes => Assets?.Items.Sum(static a => Math.Max(0L, a.Bytes)) ?? 0L;
}

public sealed record SharedAssetBundlesModel(
    string ProjectId,
    bool CanManage,
    DateTimeOffset Now,
    string PageUrl,
    IReadOnlyList<SharedAssetBundleInfo> Bundles,
    string? SelectedBundleName,
    string? SelectedVersion,
    SharedAssetListResponse? SelectedAssets,
    DashboardError? Error = null,
    DashboardError? AssetsError = null)
{
    public SharedAssetBundleInfo? SelectedBundle => SelectedBundleName is { Length: > 0 } name
        ? Bundles.FirstOrDefault(b => string.Equals(b.Name, name, StringComparison.Ordinal))
        : (Bundles.Count > 0 ? Bundles[0] : null);

    public string RollbackUrl => AppsRoutes.ActionUrl(ProjectId, AppAssetsRoutes.RollbackBundleAction);

    public string BundleUrl(string? bundle, string? version = null, string? cursor = null) =>
        AppDisplayFormat.AppendQuery(
            AppsRoutes.ListUrl(ProjectId, AppsListPanel.Bundles),
            (AppAssetsRoutes.BundleQuery, bundle),
            (AppAssetsRoutes.BundleVersionQuery, version),
            (AppAssetsRoutes.BundleCursorQuery, cursor));

    public string ConfirmRollback(SharedAssetBundleInfo bundle, SharedAssetBundleVersion target)
    {
        var mounts = bundle.MountedBy.Count switch
        {
            0 => "No active app currently mounts this bundle.",
            1 => $"This updates the active version used by {bundle.MountedBy[0]}.",
            var n => $"This updates the active version used by {n} apps: {string.Join(", ", bundle.MountedBy)}.",
        };
        return ConsoleActions.ConfirmSubmit(
            RollbackUrl,
            $"Version {target.ShortVersion} replaces active version {bundle.ShortVersion}. {mounts} Existing versioned URLs remain available.",
            $"Roll back bundle {bundle.Name}?",
            "Roll back bundle",
            danger: false,
            target: bundle.Name,
            targetKind: "Shared bundle",
            busyLabel: "Rolling back…");
    }
}
