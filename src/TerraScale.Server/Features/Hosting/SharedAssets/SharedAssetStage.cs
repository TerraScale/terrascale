using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Edge;
using TerraScale.Server.Features.Hosting.Edge.Assets;

namespace TerraScale.Server.Features.Hosting.SharedAssets;

internal sealed class SharedAssetStage(
    SharedAssetCache cache,
    ILogger<SharedAssetStage> logger) : IAppEdgeStage
{
    public int Order => 5;

    public async ValueTask<bool> TryHandleAsync(AppEdgeRequest request, CancellationToken cancellationToken)
    {
        var bindings = request.Manifest.SharedAssets;
        if (bindings.Count == 0)
        {
            return false;
        }

        var path = request.Path;
        AppSharedAssetsBinding? matched = null;
        for (var i = 0; i < bindings.Count; i++)
        {
            var candidate = bindings[i];
            if (!AppOrigins.IsValidName(candidate.Bundle) || !SharedAssetDigest.IsValidBundlePath(candidate.Path))
            {
                continue;
            }

            if (path.Length > candidate.Path.Length + 1
                && path.StartsWith(candidate.Path, StringComparison.Ordinal)
                && path[candidate.Path.Length] == '/')
            {
                if (matched is null || candidate.Path.Length > matched.Path.Length)
                {
                    matched = candidate;
                }
            }
        }

        if (matched is null)
        {
            return false;
        }

        var http = request.Http;
        var relative = path[(matched.Path.Length + 1)..];
        var bundleKey = new SharedAssetBundleKey(request.Key.ProjectId, matched.Bundle);
        var adapterKey = new AppKey(bundleKey.ProjectId, bundleKey.Name);

        if (relative.StartsWith("v/", StringComparison.Ordinal))
        {
            var secondSlash = relative.IndexOf('/', 2);
            if (secondSlash > 2 && secondSlash < relative.Length - 1)
            {
                var versionSegment = relative[2..secondSlash];
                var fileRelative = relative[(secondSlash + 1)..];
                if (AppAssetRange.HasTraversalOrForbiddenEscape(http, fileRelative))
                {
                    AppAssetStage.WriteError(http, StatusCodes.Status400BadRequest);
                    return true;
                }

                if (SharedAssetDigest.IsShortVersion(versionSegment))
                {
                    if (!cache.TryGetByShortVersion(bundleKey, versionSegment, out var versioned)
                        || versioned is null
                        || !versioned.Index.TryGet(fileRelative, out var versionedEntry)
                        || versionedEntry is null)
                    {
                        AppAssetStage.WriteError(http, StatusCodes.Status404NotFound);
                        return true;
                    }

                    await AppAssetStage.ServeEntryAsync(
                        http,
                        adapterKey,
                        versionedEntry,
                        versioned.Version,
                        immutable: true,
                        cache.Adapter,
                        cache.Compression,
                        cache.Verifier,
                        logger,
                        cancellationToken).ConfigureAwait(false);
                    return true;
                }

                if (cache.TryGetCurrent(bundleKey, out var literalCurrent)
                    && literalCurrent is not null
                    && literalCurrent.Index.TryGet(relative, out var literalEntry)
                    && literalEntry is not null)
                {
                    await AppAssetStage.ServeEntryAsync(
                        http,
                        adapterKey,
                        literalEntry,
                        literalCurrent.Version,
                        immutable: false,
                        cache.Adapter,
                        cache.Compression,
                        cache.Verifier,
                        logger,
                        cancellationToken).ConfigureAwait(false);
                    return true;
                }

                AppAssetStage.WriteError(http, StatusCodes.Status404NotFound);
                return true;
            }
        }

        if (AppAssetRange.HasTraversalOrForbiddenEscape(http, relative))
        {
            AppAssetStage.WriteError(http, StatusCodes.Status400BadRequest);
            return true;
        }

        if (!cache.TryGetCurrent(bundleKey, out var current)
            || current is null
            || !current.Index.TryGet(relative, out var entry)
            || entry is null)
        {
            return false;
        }

        await AppAssetStage.ServeEntryAsync(
            http,
            adapterKey,
            entry,
            current.Version,
            immutable: false,
            cache.Adapter,
            cache.Compression,
            cache.Verifier,
            logger,
            cancellationToken).ConfigureAwait(false);
        return true;
    }
}
