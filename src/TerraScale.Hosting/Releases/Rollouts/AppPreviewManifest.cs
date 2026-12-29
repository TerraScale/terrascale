using System.Buffers;
using System.Text.Json;
using TerraScale.Engine;

namespace TerraScale.Hosting;

public sealed record AppPreviewBindingSummary(
    bool SharesLiveDatabases,
    bool SharesLiveBuckets,
    string BindingWarning,
    IReadOnlyDictionary<string, string> EffectiveDatabases,
    IReadOnlyDictionary<string, string> EffectiveBuckets);

public readonly union AppPreviewManifestResult(JsonElement, HostingError);

public static class AppPreviewManifest
{
    private const string ManagedAppsBucket = "hosted_apps";
    private const string TenantDatabasePrefix = "tenant_";

    public static HostingError? ValidateOverrides(
        AppManifest manifest,
        IReadOnlyDictionary<string, string>? databaseOverrides,
        IReadOnlyDictionary<string, string>? bucketOverrides)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        if (databaseOverrides is { Count: > 0 })
        {
            foreach (var (binding, dbName) in databaseOverrides)
            {
                if (!manifest.Databases.TryGetValue(binding, out var declared))
                {
                    return HostingError.Invalid($"databaseOverrides.{binding} does not match any database binding in the manifest.");
                }

                if (declared.Tenant)
                {
                    return HostingError.Invalid($"databaseOverrides.{binding} cannot override a tenant database binding.");
                }

                if (!Identifiers.IsValidName(dbName)
                    || dbName.StartsWith('_')
                    || dbName.StartsWith(TenantDatabasePrefix, StringComparison.Ordinal))
                {
                    return HostingError.Invalid($"databaseOverrides.{binding} must be a valid non-reserved database name.");
                }
            }
        }

        if (bucketOverrides is { Count: > 0 })
        {
            foreach (var (binding, bucketName) in bucketOverrides)
            {
                if (!manifest.Buckets.ContainsKey(binding))
                {
                    return HostingError.Invalid($"bucketOverrides.{binding} does not match any bucket binding in the manifest.");
                }

                if (!Identifiers.IsValidName(bucketName)
                    || bucketName.StartsWith('_')
                    || string.Equals(bucketName, ManagedAppsBucket, StringComparison.Ordinal))
                {
                    return HostingError.Invalid($"bucketOverrides.{binding} must be a valid non-reserved bucket name.");
                }
            }
        }

        return null;
    }

    public static AppPreviewManifestResult BuildEffectiveManifest(
        JsonElement rawManifest,
        IReadOnlyDictionary<string, string>? databaseOverrides,
        IReadOnlyDictionary<string, string>? bucketOverrides,
        AppPlanLimits? limits = null)
    {
        if (rawManifest.ValueKind != JsonValueKind.Object)
        {
            return HostingError.Invalid("Manifest must be a JSON object.");
        }

        var buffer = new ArrayBufferWriter<byte>(512);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var prop in rawManifest.EnumerateObject())
            {
                if (string.Equals(prop.Name, "crons", StringComparison.Ordinal)
                    || string.Equals(prop.Name, "queues", StringComparison.Ordinal))
                {
                    continue;
                }

                if (string.Equals(prop.Name, "databases", StringComparison.Ordinal)
                    && prop.Value.ValueKind == JsonValueKind.Object
                    && databaseOverrides is { Count: > 0 })
                {
                    writer.WritePropertyName(prop.Name);
                    WriteOverriddenBindings(writer, prop.Value, databaseOverrides);
                    continue;
                }

                if (string.Equals(prop.Name, "buckets", StringComparison.Ordinal)
                    && prop.Value.ValueKind == JsonValueKind.Object
                    && bucketOverrides is { Count: > 0 })
                {
                    writer.WritePropertyName(prop.Name);
                    WriteOverriddenBindings(writer, prop.Value, bucketOverrides);
                    continue;
                }

                prop.WriteTo(writer);
            }

            writer.WriteEndObject();
        }

        using var doc = JsonDocument.Parse(buffer.WrittenMemory);
        var effective = doc.RootElement.Clone();
        if (limits is not null && AppManifestReader.Read(effective, limits) is HostingError error)
        {
            return error;
        }

        return effective;
    }

    public static AppPreviewBindingSummary SummarizeBindings(
        JsonElement? rawManifest,
        IReadOnlyDictionary<string, string>? databaseOverrides,
        IReadOnlyDictionary<string, string>? bucketOverrides)
    {
        var effectiveDbs = new Dictionary<string, string>(StringComparer.Ordinal);
        var effectiveBuckets = new Dictionary<string, string>(StringComparer.Ordinal);
        var sharedDbs = new List<string>();
        var sharedBuckets = new List<string>();
        var hasTenantDb = false;

        if (rawManifest is { ValueKind: JsonValueKind.Object } manifest)
        {
            if (manifest.TryGetProperty("databases", out var dbsEl) && dbsEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in dbsEl.EnumerateObject())
                {
                    if (prop.Value.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var isTenant = prop.Value.TryGetProperty("tenant", out var tenantEl)
                        && tenantEl.ValueKind == JsonValueKind.True;
                    if (isTenant)
                    {
                        hasTenantDb = true;
                        effectiveDbs[prop.Name] = "<tenant>";
                        continue;
                    }

                    var original = prop.Value.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String
                        ? nameEl.GetString() ?? string.Empty
                        : string.Empty;
                    if (databaseOverrides is not null && databaseOverrides.TryGetValue(prop.Name, out var overridden))
                    {
                        effectiveDbs[prop.Name] = overridden;
                        if (string.Equals(overridden, original, StringComparison.Ordinal))
                        {
                            sharedDbs.Add($"{prop.Name} -> {original}");
                        }
                    }
                    else if (original.Length > 0)
                    {
                        effectiveDbs[prop.Name] = original;
                        sharedDbs.Add($"{prop.Name} -> {original}");
                    }
                }
            }

            if (manifest.TryGetProperty("buckets", out var bucketsEl) && bucketsEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in bucketsEl.EnumerateObject())
                {
                    if (prop.Value.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var original = prop.Value.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String
                        ? nameEl.GetString() ?? string.Empty
                        : string.Empty;
                    if (bucketOverrides is not null && bucketOverrides.TryGetValue(prop.Name, out var overridden))
                    {
                        effectiveBuckets[prop.Name] = overridden;
                        if (string.Equals(overridden, original, StringComparison.Ordinal))
                        {
                            sharedBuckets.Add($"{prop.Name} -> {original}");
                        }
                    }
                    else if (original.Length > 0)
                    {
                        effectiveBuckets[prop.Name] = original;
                        sharedBuckets.Add($"{prop.Name} -> {original}");
                    }
                }
            }
        }

        var sharesDbs = sharedDbs.Count > 0 || hasTenantDb;
        var sharesBuckets = sharedBuckets.Count > 0;
        var warning = BuildWarning(sharedDbs, sharedBuckets, hasTenantDb, effectiveDbs.Count > 0, effectiveBuckets.Count > 0);
        return new AppPreviewBindingSummary(sharesDbs, sharesBuckets, warning, effectiveDbs, effectiveBuckets);
    }

    private static string BuildWarning(
        List<string> sharedDbs,
        List<string> sharedBuckets,
        bool hasTenantDb,
        bool hasAnyDb,
        bool hasAnyBucket)
    {
        if (sharedDbs.Count > 0 || hasTenantDb)
        {
            var dbList = sharedDbs.Count > 0 ? string.Join(", ", sharedDbs) : "tenant databases";
            var tenantSuffix = sharedDbs.Count > 0 && hasTenantDb ? " plus tenant databases" : string.Empty;
            var bucketSuffix = sharedBuckets.Count > 0 ? $" and live bucket bindings ({string.Join(", ", sharedBuckets)})" : string.Empty;
            return $"WARNING: This preview uses the SAME database bindings as the live app ({dbList}{tenantSuffix}){bucketSuffix}. Any writes made through this preview URL modify live app data. Supply databaseOverrides and bucketOverrides when creating a preview to target isolated databases and buckets.";
        }

        if (sharedBuckets.Count > 0)
        {
            return $"WARNING: This preview uses the SAME bucket bindings as the live app ({string.Join(", ", sharedBuckets)}). Supply bucketOverrides when creating a preview to target isolated buckets.";
        }

        if (hasAnyDb || hasAnyBucket)
        {
            return "Preview uses overridden database and bucket bindings and does not target live bindings.";
        }

        return "Preview declares no database or bucket bindings.";
    }

    private static void WriteOverriddenBindings(
        Utf8JsonWriter writer,
        JsonElement bindingsObject,
        IReadOnlyDictionary<string, string> overrides)
    {
        writer.WriteStartObject();
        foreach (var entry in bindingsObject.EnumerateObject())
        {
            writer.WritePropertyName(entry.Name);
            if (entry.Value.ValueKind == JsonValueKind.Object && overrides.TryGetValue(entry.Name, out var replacement))
            {
                writer.WriteStartObject();
                var wroteName = false;
                foreach (var field in entry.Value.EnumerateObject())
                {
                    if (string.Equals(field.Name, "name", StringComparison.Ordinal))
                    {
                        writer.WriteString("name", replacement);
                        wroteName = true;
                    }
                    else
                    {
                        field.WriteTo(writer);
                    }
                }

                if (!wroteName)
                {
                    writer.WriteString("name", replacement);
                }

                writer.WriteEndObject();
            }
            else
            {
                entry.Value.WriteTo(writer);
            }
        }

        writer.WriteEndObject();
    }
}
