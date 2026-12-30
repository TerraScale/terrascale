using System.Text.Json;
using TerraScale.Engine;

namespace TerraScale.Hosting;

public static partial class AppManifestReader
{
    private static HostingError? ReadAssets(
        Dictionary<string, JsonElement> root,
        out AppAssetsBinding? assets)
    {
        assets = null;
        if (!root.TryGetValue("assets", out var assetsEl))
        {
            return null;
        }

        var err = ReadObjectProperties(assetsEl, "assets", AssetsKeys, out var props);
        if (err is not null)
        {
            return HostingError.Invalid("assets must be an object with path and optional directory. Omit assets when the app has no static files.");
        }

        string? directory = null;
        if (props.TryGetValue("directory", out var dirEl) && dirEl.ValueKind != JsonValueKind.Null)
        {
            if (dirEl.ValueKind != JsonValueKind.String || !IsSafeRelativePath(dirEl.GetString()))
            {
                return HostingError.Invalid("assets.directory must be a safe relative path without leading '/', '\\', control characters or '..' segments.");
            }

            directory = dirEl.GetString();
        }

        var pathRes = ReadRequiredString(props, "path", "assets");
        if (pathRes.Error is not null)
        {
            return HostingError.Invalid("assets.path is required. Set it to a prefix such as \"/assets\".");
        }

        if (pathRes.Value == "/")
        {
            return HostingError.Invalid("assets.path cannot be \"/\". Use a prefix such as \"/assets\".");
        }

        if (!IsValidMountPath(pathRes.Value))
        {
            return HostingError.Invalid("assets.path must start with \"/\", have no trailing \"/\", use only ASCII letters, digits, '-' or '_', and no segment starting with '_'.");
        }

        assets = new AppAssetsBinding(directory, pathRes.Value!);
        return null;
    }

    private static HostingError? ReadUploads(
        Dictionary<string, JsonElement> root,
        IReadOnlyDictionary<string, AppBucketBinding> buckets,
        AppAssetsBinding? assets,
        AppPlanLimits plan,
        out IReadOnlyList<AppUploadBinding> uploads)
    {
        var list = new List<AppUploadBinding>();
        uploads = list;
        if (!root.TryGetValue("uploads", out var uploadsEl))
        {
            return null;
        }

        if (uploadsEl.ValueKind != JsonValueKind.Array)
        {
            return HostingError.Invalid("uploads must be an array.");
        }

        if (uploadsEl.GetArrayLength() > MaxUploads)
        {
            return HostingError.Invalid($"uploads cannot contain more than {MaxUploads} entries.");
        }

        var seenPaths = new HashSet<string>(StringComparer.Ordinal);
        if (assets is not null)
        {
            seenPaths.Add(assets.Path);
        }

        var index = 0;
        foreach (var item in uploadsEl.EnumerateArray())
        {
            var itemPath = $"uploads[{index}]";
            var err = ReadObjectProperties(item, itemPath, UploadKeys, out var props);
            if (err is not null)
            {
                return err;
            }

            var pathRes = ReadRequiredString(props, "path", itemPath);
            if (pathRes.Error is not null)
            {
                return pathRes.Error;
            }

            var uploadPath = pathRes.Value!;
            if (!IsValidMountPath(uploadPath))
            {
                return HostingError.Invalid($"{itemPath}.path must be \"/\" or start with \"/\", have no trailing \"/\", use only ASCII letters, digits, '-' or '_', and no segment starting with '_'.");
            }

            if (assets is not null && uploadPath == assets.Path)
            {
                return HostingError.Invalid($"{itemPath}.path conflicts with assets.path (\"{assets.Path}\"). Choose a different path.");
            }

            if (!seenPaths.Add(uploadPath))
            {
                return HostingError.Invalid($"{itemPath}.path duplicates upload path \"{uploadPath}\". Give each upload binding a unique path.");
            }

            var bucketRes = ReadRequiredString(props, "bucket", itemPath);
            if (bucketRes.Error is not null)
            {
                return bucketRes.Error;
            }

            var bucketName = bucketRes.Value!;
            if (!Identifiers.IsValidName(bucketName))
            {
                return HostingError.Invalid($"{itemPath}.bucket must be a valid bucket binding name.");
            }

            if (!buckets.TryGetValue(bucketName, out var bucketBinding))
            {
                return HostingError.Invalid($"{itemPath}.bucket references unknown binding \"{bucketName}\". Declare it in buckets with access \"write\".");
            }

            if (bucketBinding.Access != AppAccess.Write)
            {
                return HostingError.Invalid($"{itemPath}.bucket \"{bucketName}\" has read-only access. Set buckets.{bucketName}.access to \"write\".");
            }

            var prefix = string.Empty;
            if (props.TryGetValue("prefix", out var prefixEl))
            {
                if (prefixEl.ValueKind != JsonValueKind.String || !IsSafeUploadPrefix(prefixEl.GetString()))
                {
                    return HostingError.Invalid($"{itemPath}.prefix must be at most {MaxUploadPrefixLength} characters without leading '/', '\\', '//', control characters or '..' segments.");
                }

                prefix = prefixEl.GetString()!;
            }

            if (!props.TryGetValue("maxBytes", out var maxEl)
                || maxEl.ValueKind != JsonValueKind.Number
                || !maxEl.TryGetInt64(out var maxBytes)
                || maxBytes < 1)
            {
                return HostingError.Invalid($"{itemPath}.maxBytes is required and must be a positive integer.");
            }

            if (maxBytes > plan.MaxUploadBytes)
            {
                return HostingError.Invalid($"{itemPath}.maxBytes ({maxBytes}) exceeds the plan limit of {plan.MaxUploadBytes} bytes. Set {itemPath}.maxBytes to {plan.MaxUploadBytes} or less.");
            }

            var access = AppUploadAccess.User;
            if (props.TryGetValue("access", out var accessEl))
            {
                if (accessEl.ValueKind != JsonValueKind.String)
                {
                    return HostingError.Invalid($"{itemPath}.access must be \"user\", \"public\" or \"authorize\".");
                }

                switch (accessEl.GetString())
                {
                    case "user":
                        access = AppUploadAccess.User;
                        break;
                    case "public":
                        access = AppUploadAccess.Public;
                        break;
                    case "authorize":
                        access = AppUploadAccess.Authorize;
                        break;
                    default:
                        return HostingError.Invalid($"{itemPath}.access must be \"user\", \"public\" or \"authorize\".");
                }
            }

            list.Add(new AppUploadBinding(uploadPath, bucketName, prefix, maxBytes, access));
            index++;
        }

        return null;
    }

    private static HostingError? ReadFetch(
        Dictionary<string, JsonElement> root,
        out IReadOnlyList<string> fetchAllow)
    {
        var list = new List<string>();
        fetchAllow = list;
        if (!root.TryGetValue("fetch", out var fetchEl))
        {
            return null;
        }

        var err = ReadObjectProperties(fetchEl, "fetch", FetchKeys, out var props);
        if (err is not null)
        {
            return err;
        }

        if (!props.TryGetValue("allow", out var allowEl))
        {
            return null;
        }

        if (allowEl.ValueKind != JsonValueKind.Array)
        {
            return HostingError.Invalid("fetch.allow must be an array of host patterns.");
        }

        if (allowEl.GetArrayLength() > MaxFetchAllow)
        {
            return HostingError.Invalid($"fetch.allow cannot contain more than {MaxFetchAllow} entries.");
        }

        var seen = new HashSet<(string Host, int Port)>();
        var index = 0;
        foreach (var entry in allowEl.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.String)
            {
                return HostingError.Invalid($"fetch.allow[{index}] must be a string hostname, host:port or *.domain pattern.");
            }

            var allowed = NormalizeFetchAllowEntry(entry.GetString(), out var hostKey, out var portKey, out var hostError);
            if (allowed is null)
            {
                return HostingError.Invalid($"fetch.allow[{index}] {hostError}");
            }

            if (!seen.Add((hostKey, portKey)))
            {
                return HostingError.Invalid($"fetch.allow[{index}] duplicates \"{allowed}\". Remove the duplicate entry.");
            }

            list.Add(allowed);
            index++;
        }

        return null;
    }

    private static HostingError? ReadSharedAssets(
        Dictionary<string, JsonElement> root,
        AppAssetsBinding? assets,
        IReadOnlyList<AppUploadBinding> uploads,
        IReadOnlyList<AppRouteBinding> routes,
        out IReadOnlyList<AppSharedAssetsBinding> sharedAssets)
    {
        var list = new List<AppSharedAssetsBinding>();
        sharedAssets = list;
        if (!root.TryGetValue("sharedAssets", out var sharedEl))
        {
            return null;
        }

        if (sharedEl.ValueKind != JsonValueKind.Array)
        {
            return HostingError.Invalid("sharedAssets must be an array.");
        }

        if (sharedEl.GetArrayLength() > MaxSharedAssets)
        {
            return HostingError.Invalid($"sharedAssets cannot contain more than {MaxSharedAssets} entries.");
        }

        var seenBundles = new HashSet<string>(StringComparer.Ordinal);
        var seenPaths = new List<string>();
        var index = 0;
        foreach (var item in sharedEl.EnumerateArray())
        {
            var itemPath = $"sharedAssets[{index}]";
            var err = ReadObjectProperties(item, itemPath, SharedAssetsKeys, out var props);
            if (err is not null)
            {
                return err;
            }

            var bundleRes = ReadRequiredString(props, "bundle", itemPath);
            if (bundleRes.Error is not null)
            {
                return bundleRes.Error;
            }

            var bundle = bundleRes.Value!;
            if (!IsValidBundleName(bundle))
            {
                return HostingError.Invalid($"{itemPath}.bundle must be 1 to {MaxBundleNameLength} lowercase ASCII letters, digits, hyphens or underscores, starting with a letter and not ending with '-'.");
            }

            if (!seenBundles.Add(bundle))
            {
                return HostingError.Invalid($"{itemPath}.bundle duplicates \"{bundle}\". List each shared asset bundle only once.");
            }

            var pathRes = ReadRequiredString(props, "path", itemPath);
            if (pathRes.Error is not null)
            {
                return pathRes.Error;
            }

            var mountPath = pathRes.Value!;
            if (mountPath == "/")
            {
                return HostingError.Invalid($"{itemPath}.path cannot be \"/\". Use a prefix such as \"/assets\".");
            }

            if (!IsValidMountPath(mountPath))
            {
                return HostingError.Invalid($"{itemPath}.path must start with \"/\", have no trailing \"/\", use only ASCII letters, digits, '-' or '_', and no segment starting with '_'.");
            }

            if (assets is not null && PathsOverlap(mountPath, assets.Path))
            {
                return HostingError.Invalid($"{itemPath}.path (\"{mountPath}\") conflicts with assets.path (\"{assets.Path}\"). Choose a non-overlapping path.");
            }

            for (var i = 0; i < uploads.Count; i++)
            {
                if (PathsOverlap(mountPath, uploads[i].Path))
                {
                    return HostingError.Invalid($"{itemPath}.path (\"{mountPath}\") conflicts with uploads[{i}].path (\"{uploads[i].Path}\"). Choose a non-overlapping path.");
                }
            }

            for (var i = 0; i < routes.Count; i++)
            {
                if (routes[i].Path != "/" && PathsOverlap(mountPath, routes[i].Path))
                {
                    return HostingError.Invalid($"{itemPath}.path (\"{mountPath}\") conflicts with routes[{i}].path (\"{routes[i].Path}\"). Choose a non-overlapping path.");
                }
            }

            for (var i = 0; i < seenPaths.Count; i++)
            {
                if (PathsOverlap(mountPath, seenPaths[i]))
                {
                    return HostingError.Invalid($"{itemPath}.path (\"{mountPath}\") conflicts with sharedAssets[{i}].path (\"{seenPaths[i]}\"). Choose non-overlapping paths.");
                }
            }

            seenPaths.Add(mountPath);
            list.Add(new AppSharedAssetsBinding(bundle, mountPath));
            index++;
        }

        return null;
    }

    private static HostingError? ReadExposes(
        Dictionary<string, JsonElement> root,
        out IReadOnlyList<string> exposes)
    {
        var list = new List<string>();
        exposes = list;
        if (!root.TryGetValue("exposes", out var exposesEl))
        {
            return null;
        }

        if (exposesEl.ValueKind != JsonValueKind.Array)
        {
            return HostingError.Invalid("exposes must be an array of export names.");
        }

        if (exposesEl.GetArrayLength() > MaxExposes)
        {
            return HostingError.Invalid($"exposes cannot contain more than {MaxExposes} entries.");
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var entry in exposesEl.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.String)
            {
                return HostingError.Invalid($"exposes[{index}] must be a string export name.");
            }

            var exportName = entry.GetString()!;
            if (!IsExportName(exportName))
            {
                return HostingError.Invalid($"exposes[{index}] must match ^[a-z][a-z0-9_]{{0,63}}$.");
            }

            if (IsReservedExposeExport(exportName))
            {
                return HostingError.Invalid($"exposes[{index}] cannot expose reserved export \"{exportName}\".");
            }

            if (!seen.Add(exportName))
            {
                return HostingError.Invalid($"exposes[{index}] duplicates \"{exportName}\". Remove the duplicate entry.");
            }

            list.Add(exportName);
            index++;
        }

        return null;
    }

    private static HostingError? ReadSockets(
        Dictionary<string, JsonElement> root,
        out IReadOnlyList<string> origins)
    {
        var list = new List<string>();
        origins = list;
        if (!root.TryGetValue("sockets", out var socketsEl))
        {
            return null;
        }

        var err = ReadObjectProperties(socketsEl, "sockets", SocketKeys, out var props);
        if (err is not null)
        {
            return err;
        }

        if (!props.TryGetValue("origins", out var originsEl))
        {
            return null;
        }

        if (originsEl.ValueKind != JsonValueKind.Array)
        {
            return HostingError.Invalid("sockets.origins must be an array of origin strings.");
        }

        if (originsEl.GetArrayLength() > MaxSocketOrigins)
        {
            return HostingError.Invalid($"sockets.origins cannot contain more than {MaxSocketOrigins} entries.");
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var entry in originsEl.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.String)
            {
                return HostingError.Invalid($"sockets.origins[{index}] must be an origin string such as \"https://example.com\".");
            }

            var origin = NormalizeOrigin(entry.GetString(), out var originError);
            if (origin is null)
            {
                return HostingError.Invalid($"sockets.origins[{index}] {originError}");
            }

            if (!seen.Add(origin))
            {
                return HostingError.Invalid($"sockets.origins[{index}] duplicates \"{origin}\". Remove the duplicate entry.");
            }

            list.Add(origin);
            index++;
        }

        return null;
    }

}
