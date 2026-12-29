using System.Text.Json;
using TerraScale.Engine;

namespace TerraScale.Hosting;

public static partial class AppManifestReader
{
    private static HostingError? ReadLimits(
        Dictionary<string, JsonElement> root,
        AppPlanLimits plan,
        out AppManifestLimits limits)
    {
        var defaults = new AppManifestLimits();
        limits = defaults;

        var memoryMb = defaults.MemoryMb;
        var timeoutMs = defaults.TimeoutMs;
        var concurrency = defaults.Concurrency;

        if (root.TryGetValue("limits", out var limitsEl))
        {
            var err = ReadObjectProperties(limitsEl, "limits", LimitKeys, out var props);
            if (err is not null)
            {
                return err;
            }

            if (props.TryGetValue("memoryMb", out var memEl))
            {
                if (memEl.ValueKind != JsonValueKind.Number || !memEl.TryGetInt32(out memoryMb) || memoryMb < 1)
                {
                    return HostingError.Invalid("limits.memoryMb must be a positive integer.");
                }
            }

            if (props.TryGetValue("timeoutMs", out var timeEl))
            {
                if (timeEl.ValueKind != JsonValueKind.Number || !timeEl.TryGetInt32(out timeoutMs) || timeoutMs < 1)
                {
                    return HostingError.Invalid("limits.timeoutMs must be a positive integer.");
                }
            }

            if (props.TryGetValue("concurrency", out var concEl))
            {
                if (concEl.ValueKind != JsonValueKind.Number || !concEl.TryGetInt32(out concurrency) || concurrency < 1)
                {
                    return HostingError.Invalid("limits.concurrency must be a positive integer.");
                }
            }
        }

        if (memoryMb > plan.MemoryMb)
        {
            return HostingError.Invalid($"limits.memoryMb ({memoryMb}) exceeds the plan limit of {plan.MemoryMb} MiB. Set limits.memoryMb to {plan.MemoryMb} or less.");
        }

        if (TimeSpan.FromMilliseconds(timeoutMs) > plan.Timeout)
        {
            var planMs = (long)Math.Floor(plan.Timeout.TotalMilliseconds);
            return HostingError.Invalid($"limits.timeoutMs ({timeoutMs}) exceeds the plan limit of {planMs} ms. Set limits.timeoutMs to {planMs} or less.");
        }

        if (concurrency > plan.Concurrency)
        {
            return HostingError.Invalid($"limits.concurrency ({concurrency}) exceeds the plan limit of {plan.Concurrency}. Set limits.concurrency to {plan.Concurrency} or less.");
        }

        limits = new AppManifestLimits(memoryMb, timeoutMs, concurrency);
        return null;
    }

    private static HostingError? ReadTenancy(
        Dictionary<string, JsonElement> root,
        out AppTenancyBinding? tenancy)
    {
        tenancy = null;
        if (!root.TryGetValue("tenancy", out var tenancyEl))
        {
            return null;
        }

        var err = ReadObjectProperties(tenancyEl, "tenancy", TenancyKeys, out var props);
        if (err is not null)
        {
            return err;
        }

        if (!props.TryGetValue("required", out var requiredEl)
            || requiredEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return HostingError.Invalid("tenancy.required is required and must be a boolean.");
        }

        var required = requiredEl.GetBoolean();
        string? feature = null;
        if (props.TryGetValue("feature", out var featureEl) && featureEl.ValueKind != JsonValueKind.Null)
        {
            if (featureEl.ValueKind != JsonValueKind.String || !IsValidFeatureKey(featureEl.GetString()))
            {
                return HostingError.Invalid($"tenancy.feature must be 1 to {MaxFeatureKeyLength} ASCII letters, digits, dots, underscores or hyphens, starting with a letter or digit.");
            }

            feature = featureEl.GetString();
        }

        tenancy = new AppTenancyBinding(required, feature);
        return null;
    }

    private static HostingError? ReadObservability(
        Dictionary<string, JsonElement> root,
        out AppObservabilityBinding? observability)
    {
        observability = null;
        if (!root.TryGetValue("observability", out var obsEl))
        {
            return null;
        }

        var err = ReadObjectProperties(obsEl, "observability", ObservabilityKeys, out var props);
        if (err is not null)
        {
            return err;
        }

        var errorsErr = ReadOptionalBool(props, "errors", "observability", true, out var errors);
        if (errorsErr is not null)
        {
            return errorsErr;
        }

        var browserErr = ReadOptionalBool(props, "browser", "observability", false, out var browser);
        if (browserErr is not null)
        {
            return browserErr;
        }

        var analyticsErr = ReadOptionalBool(props, "analytics", "observability", false, out var analytics);
        if (analyticsErr is not null)
        {
            return analyticsErr;
        }

        observability = new AppObservabilityBinding(errors, browser, analytics);
        return null;
    }

    private static HostingError? ReadOptionalBool(
        Dictionary<string, JsonElement> props,
        string key,
        string parentPath,
        bool defaultValue,
        out bool value)
    {
        value = defaultValue;
        if (!props.TryGetValue(key, out var el))
        {
            return null;
        }

        if (el.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return HostingError.Invalid($"{parentPath}.{key} must be a boolean.");
        }

        value = el.GetBoolean();
        return null;
    }

    private static HostingError? ReadScope(
        Dictionary<string, JsonElement> props,
        string parentPath,
        AppTenancyBinding? tenancy,
        AppAccess access,
        out AppDataScope scope)
    {
        scope = AppDataScope.Unscoped;
        if (props.TryGetValue("scope", out var scopeEl))
        {
            if (scopeEl.ValueKind != JsonValueKind.String)
            {
                return HostingError.Invalid($"{parentPath}.scope must be \"tenant\" or \"shared\".");
            }

            switch (scopeEl.GetString())
            {
                case "tenant":
                    scope = AppDataScope.Tenant;
                    break;
                case "shared":
                    scope = AppDataScope.Shared;
                    break;
                default:
                    return HostingError.Invalid($"{parentPath}.scope must be \"tenant\" or \"shared\".");
            }
        }

        if (tenancy?.Required == true && scope == AppDataScope.Unscoped)
        {
            return HostingError.Invalid($"{parentPath}.scope is required when tenancy.required is true. Set it to \"tenant\" or \"shared\".");
        }

        if (scope == AppDataScope.Shared && access != AppAccess.Read)
        {
            return HostingError.Invalid($"{parentPath}.access must be \"read\" when scope is \"shared\".");
        }

        return null;
    }

    private static HostingError? ReadDatabases(
        Dictionary<string, JsonElement> root,
        AppTenancyBinding? tenancy,
        out IReadOnlyDictionary<string, AppDatabaseBinding> databases)
    {
        var map = new Dictionary<string, AppDatabaseBinding>(StringComparer.Ordinal);
        databases = map;
        if (!root.TryGetValue("databases", out var dbEl))
        {
            return null;
        }

        var err = ReadObjectProperties(dbEl, "databases", null, out var entries);
        if (err is not null)
        {
            return err;
        }

        if (entries.Count > MaxDatabases)
        {
            return HostingError.Invalid($"databases cannot contain more than {MaxDatabases} bindings.");
        }

        foreach (var (binding, value) in entries)
        {
            var path = $"databases.{binding}";
            if (!Identifiers.IsValidName(binding))
            {
                return HostingError.Invalid($"{path} is not a valid binding name. Use 1 to 63 lowercase ASCII letters, digits or underscores, starting with a letter.");
            }

            var itemErr = ReadObjectProperties(value, path, DatabaseKeys, out var props);
            if (itemErr is not null)
            {
                return itemErr;
            }

            var tenant = false;
            if (props.TryGetValue("tenant", out var tenantEl))
            {
                if (tenantEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    return HostingError.Invalid($"{path}.tenant must be a boolean.");
                }

                tenant = tenantEl.GetBoolean();
            }

            var accessErr = ReadAccess(props, path, out var access);
            if (accessErr is not null)
            {
                return accessErr;
            }

            string? dbName = null;
            if (props.TryGetValue("name", out var nameEl) && nameEl.ValueKind != JsonValueKind.Null)
            {
                if (nameEl.ValueKind != JsonValueKind.String)
                {
                    return HostingError.Invalid($"{path}.name must be a string.");
                }

                dbName = nameEl.GetString();
            }

            if (tenant)
            {
                if (dbName is not null)
                {
                    return HostingError.Invalid($"{path}.name must be omitted when tenant is true. Remove {path}.name.");
                }
            }
            else if (!Identifiers.IsValidName(dbName))
            {
                return HostingError.Invalid($"{path}.name is required for non-tenant bindings and must be 1 to 63 lowercase ASCII letters, digits or underscores, starting with a letter.");
            }

            var scopeErr = ReadScope(props, path, tenancy, access, out var scope);
            if (scopeErr is not null)
            {
                return scopeErr;
            }

            if (tenant && scope == AppDataScope.Shared)
            {
                return HostingError.Invalid($"{path}.scope cannot be \"shared\" when tenant is true. Set {path}.scope to \"tenant\".");
            }

            var tenantField = "tenant_id";
            if (props.TryGetValue("tenantField", out var tenantFieldEl))
            {
                if (tenant)
                {
                    return HostingError.Invalid($"{path}.tenantField must be omitted when tenant is true. Remove {path}.tenantField.");
                }

                if (scope == AppDataScope.Shared)
                {
                    return HostingError.Invalid($"{path}.tenantField cannot be set when scope is \"shared\". Remove {path}.tenantField.");
                }

                if (scope == AppDataScope.Unscoped)
                {
                    return HostingError.Invalid($"{path}.tenantField requires scope \"tenant\". Set {path}.scope to \"tenant\" or remove {path}.tenantField.");
                }

                if (tenantFieldEl.ValueKind != JsonValueKind.String)
                {
                    return HostingError.Invalid($"{path}.tenantField must be a string field name.");
                }

                var fieldValue = tenantFieldEl.GetString();
                if (!Identifiers.IsValidName(fieldValue))
                {
                    return HostingError.Invalid($"{path}.tenantField must be 1 to 63 lowercase ASCII letters, digits or underscores, starting with a letter.");
                }

                if (IsReservedTenantField(fieldValue!))
                {
                    return HostingError.Invalid($"{path}.tenantField cannot be reserved field \"{fieldValue}\".");
                }

                tenantField = fieldValue!;
            }

            map.Add(binding, new AppDatabaseBinding(dbName, tenant, access)
            {
                Scope = scope,
                TenantField = tenantField,
            });
        }

        return null;
    }

    private static HostingError? ReadBuckets(
        Dictionary<string, JsonElement> root,
        AppTenancyBinding? tenancy,
        out IReadOnlyDictionary<string, AppBucketBinding> buckets)
    {
        var map = new Dictionary<string, AppBucketBinding>(StringComparer.Ordinal);
        buckets = map;
        if (!root.TryGetValue("buckets", out var bucketsEl))
        {
            return null;
        }

        var err = ReadObjectProperties(bucketsEl, "buckets", null, out var entries);
        if (err is not null)
        {
            return err;
        }

        if (entries.Count > MaxBuckets)
        {
            return HostingError.Invalid($"buckets cannot contain more than {MaxBuckets} bindings.");
        }

        foreach (var (binding, value) in entries)
        {
            var path = $"buckets.{binding}";
            if (!Identifiers.IsValidName(binding))
            {
                return HostingError.Invalid($"{path} is not a valid binding name. Use 1 to 63 lowercase ASCII letters, digits or underscores, starting with a letter.");
            }

            var itemErr = ReadObjectProperties(value, path, BucketKeys, out var props);
            if (itemErr is not null)
            {
                return itemErr;
            }

            var nameRes = ReadRequiredString(props, "name", path);
            if (nameRes.Error is not null)
            {
                return nameRes.Error;
            }

            if (!Identifiers.IsValidName(nameRes.Value))
            {
                return HostingError.Invalid($"{path}.name must be 1 to 63 lowercase ASCII letters, digits or underscores, starting with a letter.");
            }

            var accessErr = ReadAccess(props, path, out var access);
            if (accessErr is not null)
            {
                return accessErr;
            }

            var scopeErr = ReadScope(props, path, tenancy, access, out var scope);
            if (scopeErr is not null)
            {
                return scopeErr;
            }

            map.Add(binding, new AppBucketBinding(nameRes.Value!, access)
            {
                Scope = scope,
            });
        }

        return null;
    }

    private static HostingError? ReadRoutes(
        Dictionary<string, JsonElement> root,
        out IReadOnlyList<AppRouteBinding> routes)
    {
        var list = new List<AppRouteBinding>();
        routes = list;
        if (!root.TryGetValue("routes", out var routesEl))
        {
            return null;
        }

        if (routesEl.ValueKind != JsonValueKind.Array)
        {
            return HostingError.Invalid("routes must be an array.");
        }

        if (routesEl.GetArrayLength() > MaxRoutes)
        {
            return HostingError.Invalid($"routes cannot contain more than {MaxRoutes} entries.");
        }

        var seen = new HashSet<(string Host, string Path)>();
        var index = 0;
        foreach (var item in routesEl.EnumerateArray())
        {
            var itemPath = $"routes[{index}]";
            var err = ReadObjectProperties(item, itemPath, RouteKeys, out var props);
            if (err is not null)
            {
                return err;
            }

            var hostRes = ReadRequiredString(props, "host", itemPath);
            if (hostRes.Error is not null)
            {
                return hostRes.Error;
            }

            var host = NormalizeHostPattern(hostRes.Value, out var wildcard, out var hostError);
            if (host is null)
            {
                return HostingError.Invalid($"{itemPath}.host {hostError}");
            }

            var routePath = "/";
            if (props.TryGetValue("path", out var pathEl))
            {
                if (pathEl.ValueKind != JsonValueKind.String || !IsValidMountPath(pathEl.GetString()))
                {
                    return HostingError.Invalid($"{itemPath}.path must be \"/\" or start with \"/\", have no trailing \"/\", use only ASCII letters, digits, '-' or '_', and no segment starting with '_'.");
                }

                routePath = pathEl.GetString()!;
            }

            var tenant = AppTenantMode.None;
            if (props.TryGetValue("tenant", out var tenantEl))
            {
                if (tenantEl.ValueKind != JsonValueKind.String)
                {
                    return HostingError.Invalid($"{itemPath}.tenant must be \"none\" or \"subdomain\".");
                }

                switch (tenantEl.GetString())
                {
                    case "none":
                        tenant = AppTenantMode.None;
                        break;
                    case "subdomain":
                        tenant = AppTenantMode.Subdomain;
                        break;
                    default:
                        return HostingError.Invalid($"{itemPath}.tenant must be \"none\" or \"subdomain\".");
                }
            }

            if (tenant == AppTenantMode.Subdomain && !wildcard)
            {
                return HostingError.Invalid($"{itemPath}.tenant cannot be \"subdomain\" on exact host \"{host}\". Use a one-level wildcard host such as \"*.example.app\" or set tenant to \"none\".");
            }

            if (!seen.Add((host, routePath)))
            {
                return HostingError.Invalid($"{itemPath} duplicates host \"{host}\" and path \"{routePath}\". Remove or change one of the route bindings.");
            }

            var reserved = new List<string>();
            if (props.TryGetValue("reserved", out var reservedEl))
            {
                if (reservedEl.ValueKind != JsonValueKind.Array)
                {
                    return HostingError.Invalid($"{itemPath}.reserved must be an array of DNS labels.");
                }

                if (reservedEl.GetArrayLength() > MaxReservedPerRoute)
                {
                    return HostingError.Invalid($"{itemPath}.reserved cannot contain more than {MaxReservedPerRoute} labels.");
                }

                var seenLabels = new HashSet<string>(StringComparer.Ordinal);
                var labelIndex = 0;
                foreach (var entry in reservedEl.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.String)
                    {
                        return HostingError.Invalid($"{itemPath}.reserved[{labelIndex}] must be a string DNS label.");
                    }

                    var label = entry.GetString()!.ToLowerInvariant();
                    if (!IsValidDnsLabel(label))
                    {
                        return HostingError.Invalid($"{itemPath}.reserved[{labelIndex}] must be a DNS label of 1 to 63 lowercase ASCII letters, digits or hyphens, not starting or ending with '-'.");
                    }

                    if (!seenLabels.Add(label))
                    {
                        return HostingError.Invalid($"{itemPath}.reserved[{labelIndex}] duplicates \"{label}\". Remove the duplicate entry.");
                    }

                    reserved.Add(label);
                    labelIndex++;
                }
            }

            list.Add(new AppRouteBinding(host, routePath, tenant, reserved));
            index++;
        }

        return null;
    }

}
