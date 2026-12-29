using System.Text.Json;
using TerraScale.Dashboard.Pages.Apps.Models;
using TerraScale.Dashboard.Pages.Apps.Views.Traffic;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Apps.Views.Assets;

public sealed class AppAssetsSectionProvider : IAppSectionProvider
{
    public AppSection Section => AppSection.Assets;

    public async ValueTask<AppSectionRender> LoadAsync(AppSectionContext context, CancellationToken cancellationToken)
    {
        var model = await AppAssetsViewModel.LoadAppAssetsAsync(context, cancellationToken);
        return new AppSectionRender(
            typeof(AppAssetsView),
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [nameof(AppAssetsView.Model)] = model,
            });
    }
}

public sealed class SharedAssetBundlesPanelProvider : IAppListPanelProvider
{
    public AppsListPanel Panel => AppsListPanel.Bundles;

    public async ValueTask<AppSectionRender> LoadAsync(AppListPanelContext context, CancellationToken cancellationToken)
    {
        var model = await AppAssetsViewModel.LoadBundlesAsync(context, cancellationToken);
        return new AppSectionRender(
            typeof(SharedAssetBundlesView),
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [nameof(SharedAssetBundlesView.Model)] = model,
            });
    }
}

public static class AppAssetsViewModel
{
    public static async ValueTask<AppAssetsModel> LoadAppAssetsAsync(AppSectionContext context, CancellationToken cancellationToken)
    {
        var requestedVersion = context.View[AppsRoutes.VersionQuery];
        var version = AppsRoutes.IsValidVersion(requestedVersion) ? requestedVersion : null;
        var prefix = NullIfBlank(context.View[AppAssetsRoutes.PrefixQuery]);
        var cursor = NullIfBlank(context.View[AppAssetsRoutes.CursorQuery]);

        var assetsTask = context.Client.Apps.ListAssetsAsync(
            context.ProjectId,
            context.App.Name,
            version: version,
            prefix: prefix,
            limit: AppAssetsRoutes.DefaultLimit,
            cursor: cursor,
            cancellationToken: cancellationToken);
        var bundlesTask = context.Client.Apps.ListAssetBundlesAsync(context.ProjectId, cancellationToken);
        await Task.WhenAll(assetsTask, bundlesTask);

        AppAssetListResponse? assets = null;
        DashboardError? assetsError = null;
        switch (await assetsTask)
        {
            case AppAssetListResponse response:
                assets = response;
                break;
            case ApiFailure failure:
                assetsError = DashboardErrorMapper.Map(failure);
                break;
        }

        IReadOnlyList<SharedAssetBundleInfo> bundles = [];
        DashboardError? bundlesError = null;
        switch (await bundlesTask)
        {
            case SharedAssetBundleList list:
                bundles = list.Items;
                break;
            case ApiFailure failure:
                bundlesError = DashboardErrorMapper.Map(failure);
                break;
        }

        var activeRelease = context.App.Releases.FirstOrDefault(r => string.Equals(r.Version, version ?? context.App.Version, StringComparison.Ordinal))
            ?? (context.App.Releases.Count > 0 ? context.App.Releases[0] : null);
        var mountedRefs = ExtractMountedBundles(activeRelease?.Manifest, bundles);

        return new AppAssetsModel(
            context.ProjectId,
            context.App.Name,
            context.App.Version,
            version,
            prefix,
            cursor,
            context.CanManage,
            context.Now,
            context.PageUrl,
            assets,
            mountedRefs,
            context.App.Releases,
            assetsError,
            bundlesError);
    }

    public static async ValueTask<SharedAssetBundlesModel> LoadBundlesAsync(AppListPanelContext context, CancellationToken cancellationToken)
    {
        var selectedName = NullIfBlank(context.View[AppAssetsRoutes.BundleQuery]);
        var selectedVersion = NullIfBlank(context.View[AppAssetsRoutes.BundleVersionQuery]);
        var cursor = NullIfBlank(context.View[AppAssetsRoutes.BundleCursorQuery]);

        var bundlesOutcome = await context.Client.Apps.ListAssetBundlesAsync(context.ProjectId, cancellationToken);
        if (bundlesOutcome is ApiFailure failure)
        {
            return new SharedAssetBundlesModel(
                context.ProjectId,
                context.CanManage,
                context.Now,
                context.PageUrl,
                [],
                selectedName,
                selectedVersion,
                null,
                DashboardErrorMapper.Map(failure));
        }

        var bundles = bundlesOutcome switch
        {
            SharedAssetBundleList list => list.Items,
            ApiFailure => [],
        };

        var activeBundle = selectedName is not null
            ? bundles.FirstOrDefault(b => string.Equals(b.Name, selectedName, StringComparison.Ordinal))
            : (bundles.Count > 0 ? bundles[0] : null);

        SharedAssetListResponse? selectedAssets = null;
        DashboardError? assetsError = null;
        if (activeBundle is not null)
        {
            switch (await context.Client.Apps.ListAssetBundleAssetsAsync(
                context.ProjectId,
                activeBundle.Name,
                version: selectedVersion,
                limit: AppAssetsRoutes.DefaultLimit,
                cursor: cursor,
                cancellationToken: cancellationToken))
            {
                case SharedAssetListResponse response:
                    selectedAssets = response;
                    break;
                case ApiFailure err:
                    assetsError = DashboardErrorMapper.Map(err);
                    break;
            }
        }

        return new SharedAssetBundlesModel(
            context.ProjectId,
            context.CanManage,
            context.Now,
            context.PageUrl,
            bundles,
            activeBundle?.Name,
            selectedVersion,
            selectedAssets,
            null,
            assetsError);
    }

    public static async ValueTask<ConsoleCommandOutcome> RollbackBundleAsync(
        TerraScaleClient client,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken)
    {
        var bundle = form["bundle"];
        var version = form["version"];
        var expected = form["expectedVersion"];
        if (!AppsRoutes.IsValidName(bundle) || version.Length == 0 || expected.Length == 0 || version == expected)
        {
            return new ConsoleInvalid("Choose a bundle version", "Refresh Shared assets and choose a previous version to roll back to.");
        }

        var request = new RollbackSharedAssetBundleRequest(Version: version, ExpectedVersion: expected);
        return await client.Apps.RollbackAssetBundleAsync(projectId, bundle, request, cancellationToken) switch
        {
            SharedAssetBundleInfo updated => new ConsoleApplied(
                null,
                DashboardTones.Ok,
                $"Shared bundle {updated.Name} now serves version {updated.ShortVersion}.",
                "Bundle rolled back"),
            ApiFailure failure when WorkspaceResponses.IsConflict(failure) =>
                new ConsoleInvalid("Bundle changed", "Refresh Shared assets and review the latest version before rolling back."),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    private static List<AppMountedBundleRef> ExtractMountedBundles(
        JsonElement? manifest,
        IReadOnlyList<SharedAssetBundleInfo> bundles)
    {
        if (manifest is not { ValueKind: JsonValueKind.Object } root
            || !root.TryGetProperty("sharedAssets", out var entries)
            || entries.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var list = new List<AppMountedBundleRef>();
        foreach (var entry in entries.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var name = entry.TryGetProperty("bundle", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() : null;
            var path = entry.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var matched = bundles.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.Ordinal));
            list.Add(new AppMountedBundleRef(name, AppDisplayFormat.NormalizeUntrustedPath(path), matched));
        }

        return list;
    }

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
