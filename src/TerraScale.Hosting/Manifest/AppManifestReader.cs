using System.Collections.Frozen;
using System.Text.Json;

namespace TerraScale.Hosting;

public static partial class AppManifestReader
{
    public const int MaxDatabases = 16;
    public const int MaxBuckets = 16;
    public const int MaxRoutes = 64;
    public const int MaxReservedPerRoute = 128;
    public const int MaxUploads = 32;
    public const int MaxFetchAllow = 128;
    public const int MaxSocketOrigins = 64;
    public const int MaxCrons = 32;
    public const int MaxQueues = 32;
    public const int MaxExposes = 64;
    public const int MaxSharedAssets = 32;
    public const int MaxFeatureKeyLength = 64;
    public const int MaxBundleNameLength = 63;
    public const int MaxQueueAttempts = 20;
    public const int MaxQueueConcurrency = 64;
    public const int MaxPathLength = 1024;
    public const int MaxRelativePathLength = 512;
    public const int MaxUploadPrefixLength = 256;
    public const int MaxHostLength = 253;

    private static readonly FrozenSet<string> TopLevelKeys = FrozenSet.Create(
        StringComparer.Ordinal,
        "abi", "name", "component", "wire", "instances", "limits",
        "databases", "buckets", "routes", "assets", "uploads",
        "fetch", "sockets", "crons", "queues",
        "tenancy", "observability", "exposes", "sharedAssets");

    private static readonly FrozenSet<string> TenancyKeys = FrozenSet.Create(
        StringComparer.Ordinal, "required", "feature");

    private static readonly FrozenSet<string> ObservabilityKeys = FrozenSet.Create(
        StringComparer.Ordinal, "errors", "browser", "analytics");

    private static readonly FrozenSet<string> LimitKeys = FrozenSet.Create(
        StringComparer.Ordinal, "memoryMb", "timeoutMs", "concurrency");

    private static readonly FrozenSet<string> InstancesKeys = FrozenSet.Create(
        StringComparer.Ordinal, "mode", "key", "max", "warm", "idleSeconds", "maxAgeSeconds");

    private static readonly FrozenSet<string> DatabaseKeys = FrozenSet.Create(
        StringComparer.Ordinal, "name", "tenant", "access", "scope", "tenantField");

    private static readonly FrozenSet<string> BucketKeys = FrozenSet.Create(
        StringComparer.Ordinal, "name", "access", "scope");

    private static readonly FrozenSet<string> SharedAssetsKeys = FrozenSet.Create(
        StringComparer.Ordinal, "bundle", "path");

    private static readonly FrozenSet<string> RouteKeys = FrozenSet.Create(
        StringComparer.Ordinal, "host", "path", "tenant", "reserved");

    private static readonly FrozenSet<string> AssetsKeys = FrozenSet.Create(
        StringComparer.Ordinal, "directory", "path");

    private static readonly FrozenSet<string> UploadKeys = FrozenSet.Create(
        StringComparer.Ordinal, "path", "bucket", "prefix", "maxBytes", "access");

    private static readonly FrozenSet<string> FetchKeys = FrozenSet.Create(
        StringComparer.Ordinal, "allow");

    private static readonly FrozenSet<string> SocketKeys = FrozenSet.Create(
        StringComparer.Ordinal, "origins");

    private static readonly FrozenSet<string> CronKeys = FrozenSet.Create(
        StringComparer.Ordinal, "name", "schedule", "timezone", "export");

    private static readonly FrozenSet<string> QueueKeys = FrozenSet.Create(
        StringComparer.Ordinal, "name", "database", "export", "maxAttempts", "concurrency");

    public static AppManifestResult Read(JsonElement manifest, AppPlanLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);

        var topError = ReadObjectProperties(manifest, "manifest", TopLevelKeys, out var props);
        if (topError is not null)
        {
            return topError;
        }

        if (!props.TryGetValue("abi", out var abiEl)
            || abiEl.ValueKind != JsonValueKind.Number
            || !abiEl.TryGetInt32(out var abi)
            || abi != AppPlatformLimits.Abi)
        {
            return HostingError.Invalid($"abi must be the integer {AppPlatformLimits.Abi}. Set \"abi\": {AppPlatformLimits.Abi}.");
        }

        var nameResult = ReadRequiredString(props, "name", "manifest");
        if (nameResult.Error is not null)
        {
            return nameResult.Error;
        }

        if (AppOrigins.IsReservedName(nameResult.Value))
        {
            return HostingError.Invalid($"The app name '{nameResult.Value}' is reserved. Choose another name.");
        }

        if (!AppOrigins.IsValidName(nameResult.Value))
        {
            return HostingError.Invalid("name must be 1 to 32 lowercase ASCII letters, digits or hyphens, starting with a letter and not ending with a hyphen.");
        }

        if (props.TryGetValue("component", out var componentEl))
        {
            if (componentEl.ValueKind != JsonValueKind.String || !IsSafeRelativePath(componentEl.GetString()))
            {
                return HostingError.Invalid("component must be a safe relative path without leading '/', '\\', control characters or '..' segments.");
            }
        }

        var wire = AbiFormat.Json;
        if (props.TryGetValue("wire", out var wireEl))
        {
            if (wireEl.ValueKind != JsonValueKind.String)
            {
                return HostingError.Invalid("wire must be \"json\" or \"msgpack\".");
            }

            switch (wireEl.GetString())
            {
                case "json":
                    wire = AbiFormat.Json;
                    break;
                case "msgpack":
                    wire = AbiFormat.MessagePack;
                    break;
                default:
                    return HostingError.Invalid("wire must be \"json\" or \"msgpack\".");
            }
        }

        var limitsError = ReadLimits(props, limits, out var manifestLimits);
        if (limitsError is not null)
        {
            return limitsError;
        }

        var instancesError = ReadInstances(props, manifestLimits, out var instances, out var instanceConfig);
        if (instancesError is not null)
        {
            return instancesError;
        }

        var tenancyError = ReadTenancy(props, out var tenancy);
        if (tenancyError is not null)
        {
            return tenancyError;
        }

        var observabilityError = ReadObservability(props, out var observability);
        if (observabilityError is not null)
        {
            return observabilityError;
        }

        var dbError = ReadDatabases(props, tenancy, out var databases);
        if (dbError is not null)
        {
            return dbError;
        }

        var bucketError = ReadBuckets(props, tenancy, out var buckets);
        if (bucketError is not null)
        {
            return bucketError;
        }

        var routeError = ReadRoutes(props, out var routes);
        if (routeError is not null)
        {
            return routeError;
        }

        var assetsError = ReadAssets(props, out var assets);
        if (assetsError is not null)
        {
            return assetsError;
        }

        var uploadError = ReadUploads(props, buckets, assets, limits, out var uploads);
        if (uploadError is not null)
        {
            return uploadError;
        }

        var sharedAssetsError = ReadSharedAssets(props, assets, uploads, routes, out var sharedAssets);
        if (sharedAssetsError is not null)
        {
            return sharedAssetsError;
        }

        var exposesError = ReadExposes(props, out var exposes);
        if (exposesError is not null)
        {
            return exposesError;
        }

        var fetchError = ReadFetch(props, out var fetchAllow);
        if (fetchError is not null)
        {
            return fetchError;
        }

        var socketsError = ReadSockets(props, out var socketOrigins);
        if (socketsError is not null)
        {
            return socketsError;
        }

        var cronsError = ReadCrons(props, out var crons);
        if (cronsError is not null)
        {
            return cronsError;
        }

        var queuesError = ReadQueues(props, databases, manifestLimits, out var queues);
        if (queuesError is not null)
        {
            return queuesError;
        }

        return new AppManifest(
            abi,
            nameResult.Value!,
            wire,
            instances,
            manifestLimits,
            databases,
            buckets,
            routes,
            assets,
            uploads,
            fetchAllow,
            socketOrigins,
            crons,
            queues)
        {
            Tenancy = tenancy,
            Observability = observability,
            Exposes = exposes,
            SharedAssets = sharedAssets,
            InstanceConfig = instanceConfig,
        };
    }

    private static HostingError? ReadInstances(
        Dictionary<string, JsonElement> root,
        AppManifestLimits manifestLimits,
        out AppInstances mode,
        out AppInstanceConfig config)
    {
        mode = AppInstances.Fresh;
        config = AppInstanceConfig.Fresh;
        if (!root.TryGetValue("instances", out var instancesEl))
        {
            return null;
        }

        if (instancesEl.ValueKind == JsonValueKind.String)
        {
            switch (instancesEl.GetString())
            {
                case "fresh":
                    mode = AppInstances.Fresh;
                    config = AppInstanceConfig.Fresh;
                    return null;
                case "long-lived":
                    mode = AppInstances.LongLived;
                    config = AppInstanceConfig.DefaultLongLived(manifestLimits.Concurrency);
                    return null;
                default:
                    return HostingError.Invalid("instances must be \"fresh\", \"long-lived\", or an object with \"mode\": \"long-lived\".");
            }
        }

        if (instancesEl.ValueKind != JsonValueKind.Object)
        {
            return HostingError.Invalid("instances must be \"fresh\", \"long-lived\", or an object with \"mode\": \"long-lived\".");
        }

        var objError = ReadObjectProperties(instancesEl, "instances", InstancesKeys, out var props);
        if (objError is not null)
        {
            return objError;
        }

        var modeResult = ReadRequiredString(props, "mode", "instances");
        if (modeResult.Error is not null)
        {
            return HostingError.Invalid("instances.mode is required and must be \"long-lived\".");
        }

        switch (modeResult.Value)
        {
            case "long-lived":
                break;
            case "fresh":
                return HostingError.Invalid("instances.mode must be \"long-lived\". Use \"instances\": \"fresh\" for fresh mode.");
            default:
                return HostingError.Invalid("instances.mode must be \"long-lived\".");
        }

        var keyMode = AppInstanceKeyMode.None;
        if (props.TryGetValue("key", out var keyEl))
        {
            if (keyEl.ValueKind != JsonValueKind.String)
            {
                return HostingError.Invalid("instances.key must be \"none\", \"tenant\", \"user\" or \"room\".");
            }

            switch (keyEl.GetString())
            {
                case "none":
                    keyMode = AppInstanceKeyMode.None;
                    break;
                case "tenant":
                    keyMode = AppInstanceKeyMode.Tenant;
                    break;
                case "user":
                    keyMode = AppInstanceKeyMode.User;
                    break;
                case "room":
                    keyMode = AppInstanceKeyMode.Room;
                    break;
                default:
                    return HostingError.Invalid("instances.key must be \"none\", \"tenant\", \"user\" or \"room\".");
            }
        }

        var maxInstances = Math.Clamp(manifestLimits.Concurrency, 1, AppInstanceConfig.DefaultMax);
        if (props.TryGetValue("max", out var maxEl))
        {
            if (maxEl.ValueKind != JsonValueKind.Number || !maxEl.TryGetInt32(out maxInstances) || maxInstances < 1)
            {
                return HostingError.Invalid("instances.max must be a positive integer.");
            }

            if (maxInstances > manifestLimits.Concurrency)
            {
                return HostingError.Invalid($"instances.max ({maxInstances}) cannot exceed limits.concurrency ({manifestLimits.Concurrency}). Set instances.max to {manifestLimits.Concurrency} or less.");
            }
        }

        var warmError = ReadOptionalInt(props, "warm", "instances", AppInstanceConfig.DefaultWarm, 0, AppInstanceConfig.MaxWarm, out var warm);
        if (warmError is not null)
        {
            return warmError;
        }

        if (warm > maxInstances)
        {
            return HostingError.Invalid($"instances.warm ({warm}) cannot exceed instances.max ({maxInstances}). Set instances.warm to {maxInstances} or less.");
        }

        var idleError = ReadOptionalInt(
            props,
            "idleSeconds",
            "instances",
            AppInstanceConfig.DefaultIdleSeconds,
            AppInstanceConfig.MinIdleSeconds,
            AppInstanceConfig.MaxIdleSeconds,
            out var idleSeconds);
        if (idleError is not null)
        {
            return idleError;
        }

        var maxAgeError = ReadOptionalInt(
            props,
            "maxAgeSeconds",
            "instances",
            AppInstanceConfig.DefaultMaxAgeSeconds,
            AppInstanceConfig.MinMaxAgeSeconds,
            AppInstanceConfig.MaxMaxAgeSeconds,
            out var maxAgeSeconds);
        if (maxAgeError is not null)
        {
            return maxAgeError;
        }

        mode = AppInstances.LongLived;
        config = new AppInstanceConfig(AppInstances.LongLived, keyMode, maxInstances, warm, idleSeconds, maxAgeSeconds);
        return null;
    }

    public static byte[] Canonical(AppManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteCanonical(writer, manifest);
        }

        return buffer.ToArray();
    }

    private static HostingError? ReadObjectProperties(
        JsonElement element,
        string path,
        FrozenSet<string>? allowedKeys,
        out Dictionary<string, JsonElement> properties)
    {
        properties = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (element.ValueKind != JsonValueKind.Object)
        {
            return HostingError.Invalid($"{path} must be a JSON object.");
        }

        foreach (var prop in element.EnumerateObject())
        {
            if (allowedKeys is not null && !allowedKeys.Contains(prop.Name))
            {
                var allowed = string.Join(", ", allowedKeys.Order(StringComparer.Ordinal));
                return HostingError.Invalid($"{path}.{prop.Name} is not a recognized key. Remove it or use one of: {allowed}.");
            }

            if (!properties.TryAdd(prop.Name, prop.Value))
            {
                return HostingError.Invalid($"{path}.{prop.Name} is duplicated. Keep each key only once.");
            }
        }

        return null;
    }

    private static (string? Value, HostingError? Error) ReadRequiredString(
        Dictionary<string, JsonElement> props,
        string key,
        string parentPath)
    {
        var field = parentPath == "manifest" ? key : $"{parentPath}.{key}";
        if (!props.TryGetValue(key, out var el) || el.ValueKind != JsonValueKind.String)
        {
            return (null, HostingError.Invalid($"{field} is required and must be a string."));
        }

        return (el.GetString(), null);
    }

    private static HostingError? ReadOptionalInt(
        Dictionary<string, JsonElement> props,
        string key,
        string parentPath,
        int defaultValue,
        int min,
        int max,
        out int value)
    {
        value = defaultValue;
        if (!props.TryGetValue(key, out var el))
        {
            return null;
        }

        if (el.ValueKind != JsonValueKind.Number || !el.TryGetInt32(out value) || value < min || value > max)
        {
            return HostingError.Invalid($"{parentPath}.{key} must be an integer between {min} and {max}.");
        }

        return null;
    }

    private static HostingError? ReadAccess(
        Dictionary<string, JsonElement> props,
        string parentPath,
        out AppAccess access)
    {
        access = AppAccess.Read;
        var res = ReadRequiredString(props, "access", parentPath);
        if (res.Error is not null)
        {
            return HostingError.Invalid($"{parentPath}.access is required. Set it to \"read\" or \"write\".");
        }

        switch (res.Value)
        {
            case "read":
                access = AppAccess.Read;
                return null;
            case "write":
                access = AppAccess.Write;
                return null;
            default:
                return HostingError.Invalid($"{parentPath}.access must be \"read\" or \"write\".");
        }
    }
}
