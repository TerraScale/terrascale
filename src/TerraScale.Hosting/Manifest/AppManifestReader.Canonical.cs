using System.Text.Json;

namespace TerraScale.Hosting;

public static partial class AppManifestReader
{
    private static void WriteCanonical(Utf8JsonWriter writer, AppManifest manifest)
    {
        writer.WriteStartObject();
        writer.WriteNumber("abi", manifest.Abi);
        writer.WriteString("name", manifest.Name);
        writer.WriteString("wire", manifest.Wire switch
        {
            AbiFormat.Json => "json",
            AbiFormat.MessagePack => "msgpack",
            _ => throw new ArgumentOutOfRangeException(nameof(manifest), manifest.Wire, "Unknown wire format."),
        });
        WriteInstances(writer, manifest.EffectiveInstances);

        writer.WritePropertyName("limits");
        writer.WriteStartObject();
        writer.WriteNumber("memoryMb", manifest.Limits.MemoryMb);
        writer.WriteNumber("timeoutMs", manifest.Limits.TimeoutMs);
        writer.WriteNumber("concurrency", manifest.Limits.Concurrency);
        writer.WriteEndObject();

        writer.WritePropertyName("databases");
        writer.WriteStartObject();
        foreach (var key in manifest.Databases.Keys.Order(StringComparer.Ordinal))
        {
            var db = manifest.Databases[key];
            writer.WritePropertyName(key);
            writer.WriteStartObject();
            if (db.Name is not null)
            {
                writer.WriteString("name", db.Name);
            }

            writer.WriteBoolean("tenant", db.Tenant);
            writer.WriteString("access", FormatAccess(db.Access));
            if (db.Scope != AppDataScope.Unscoped)
            {
                writer.WriteString("scope", FormatScope(db.Scope));
            }

            if (!string.Equals(db.TenantField, "tenant_id", StringComparison.Ordinal))
            {
                writer.WriteString("tenantField", db.TenantField);
            }

            writer.WriteEndObject();
        }

        writer.WriteEndObject();

        writer.WritePropertyName("buckets");
        writer.WriteStartObject();
        foreach (var key in manifest.Buckets.Keys.Order(StringComparer.Ordinal))
        {
            var bucket = manifest.Buckets[key];
            writer.WritePropertyName(key);
            writer.WriteStartObject();
            writer.WriteString("name", bucket.Name);
            writer.WriteString("access", FormatAccess(bucket.Access));
            if (bucket.Scope != AppDataScope.Unscoped)
            {
                writer.WriteString("scope", FormatScope(bucket.Scope));
            }

            writer.WriteEndObject();
        }

        writer.WriteEndObject();

        writer.WritePropertyName("routes");
        writer.WriteStartArray();
        foreach (var route in manifest.Routes)
        {
            writer.WriteStartObject();
            writer.WriteString("host", route.Host);
            writer.WriteString("path", route.Path);
            writer.WriteString("tenant", route.Tenant switch
            {
                AppTenantMode.None => "none",
                AppTenantMode.Subdomain => "subdomain",
                _ => throw new ArgumentOutOfRangeException(nameof(manifest), route.Tenant, "Unknown tenant mode."),
            });
            writer.WritePropertyName("reserved");
            writer.WriteStartArray();
            foreach (var label in route.Reserved)
            {
                writer.WriteStringValue(label);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        writer.WriteEndArray();

        if (manifest.Assets is { } assets)
        {
            writer.WritePropertyName("assets");
            writer.WriteStartObject();
            if (assets.Directory is not null)
            {
                writer.WriteString("directory", assets.Directory);
            }

            writer.WriteString("path", assets.Path);
            writer.WriteEndObject();
        }

        writer.WritePropertyName("uploads");
        writer.WriteStartArray();
        foreach (var upload in manifest.Uploads)
        {
            writer.WriteStartObject();
            writer.WriteString("path", upload.Path);
            writer.WriteString("bucket", upload.Bucket);
            writer.WriteString("prefix", upload.Prefix);
            writer.WriteNumber("maxBytes", upload.MaxBytes);
            writer.WriteString("access", upload.Access switch
            {
                AppUploadAccess.User => "user",
                AppUploadAccess.Public => "public",
                AppUploadAccess.Authorize => "authorize",
                _ => throw new ArgumentOutOfRangeException(nameof(manifest), upload.Access, "Unknown upload access."),
            });
            writer.WriteEndObject();
        }

        writer.WriteEndArray();

        writer.WritePropertyName("fetch");
        writer.WriteStartObject();
        writer.WritePropertyName("allow");
        writer.WriteStartArray();
        foreach (var host in manifest.FetchAllow)
        {
            writer.WriteStringValue(host);
        }

        writer.WriteEndArray();
        writer.WriteEndObject();

        writer.WritePropertyName("sockets");
        writer.WriteStartObject();
        writer.WritePropertyName("origins");
        writer.WriteStartArray();
        foreach (var origin in manifest.SocketOrigins)
        {
            writer.WriteStringValue(origin);
        }

        writer.WriteEndArray();
        writer.WriteEndObject();

        writer.WritePropertyName("crons");
        writer.WriteStartArray();
        foreach (var cron in manifest.Crons)
        {
            writer.WriteStartObject();
            writer.WriteString("name", cron.Name);
            writer.WriteString("schedule", cron.Schedule);
            writer.WriteString("timezone", cron.Timezone);
            writer.WriteString("export", cron.Export);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();

        writer.WritePropertyName("queues");
        writer.WriteStartArray();
        foreach (var queue in manifest.Queues)
        {
            writer.WriteStartObject();
            writer.WriteString("name", queue.Name);
            writer.WriteString("database", queue.Database);
            writer.WriteString("export", queue.Export);
            writer.WriteNumber("maxAttempts", queue.MaxAttempts);
            writer.WriteNumber("concurrency", queue.Concurrency);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();

        if (manifest.Tenancy is { } tenancy)
        {
            writer.WritePropertyName("tenancy");
            writer.WriteStartObject();
            writer.WriteBoolean("required", tenancy.Required);
            if (tenancy.Feature is not null)
            {
                writer.WriteString("feature", tenancy.Feature);
            }

            writer.WriteEndObject();
        }

        if (manifest.Observability is { } obs)
        {
            writer.WritePropertyName("observability");
            writer.WriteStartObject();
            writer.WriteBoolean("errors", obs.Errors);
            writer.WriteBoolean("browser", obs.Browser);
            writer.WriteBoolean("analytics", obs.Analytics);
            writer.WriteEndObject();
        }

        if (manifest.Exposes.Count > 0)
        {
            writer.WritePropertyName("exposes");
            writer.WriteStartArray();
            foreach (var exportName in manifest.Exposes.Order(StringComparer.Ordinal))
            {
                writer.WriteStringValue(exportName);
            }

            writer.WriteEndArray();
        }

        if (manifest.SharedAssets.Count > 0)
        {
            writer.WritePropertyName("sharedAssets");
            writer.WriteStartArray();
            foreach (var shared in manifest.SharedAssets
                .OrderBy(static item => item.Bundle, StringComparer.Ordinal)
                .ThenBy(static item => item.Path, StringComparer.Ordinal))
            {
                writer.WriteStartObject();
                writer.WriteString("bundle", shared.Bundle);
                writer.WriteString("path", shared.Path);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }

    private static void WriteInstances(Utf8JsonWriter writer, AppInstanceConfig config)
    {
        if (config.Mode == AppInstances.Fresh)
        {
            writer.WriteString("instances", "fresh");
            return;
        }

        if (config.Mode != AppInstances.LongLived)
        {
            throw new ArgumentOutOfRangeException(nameof(config), config.Mode, "Unknown instance mode.");
        }

        writer.WritePropertyName("instances");
        writer.WriteStartObject();
        writer.WriteString("mode", "long-lived");
        writer.WriteString("key", config.Key switch
        {
            AppInstanceKeyMode.None => "none",
            AppInstanceKeyMode.Tenant => "tenant",
            AppInstanceKeyMode.User => "user",
            AppInstanceKeyMode.Room => "room",
            _ => throw new ArgumentOutOfRangeException(nameof(config), config.Key, "Unknown instance key mode."),
        });
        writer.WriteNumber("max", config.Max);
        writer.WriteNumber("warm", config.Warm);
        writer.WriteNumber("idleSeconds", config.IdleSeconds);
        writer.WriteNumber("maxAgeSeconds", config.MaxAgeSeconds);
        writer.WriteEndObject();
    }

    private static string FormatAccess(AppAccess access) => access switch
    {
        AppAccess.Read => "read",
        AppAccess.Write => "write",
        _ => throw new ArgumentOutOfRangeException(nameof(access), access, "Unknown access mode."),
    };

    private static string FormatScope(AppDataScope scope) => scope switch
    {
        AppDataScope.Tenant => "tenant",
        AppDataScope.Shared => "shared",
        _ => throw new ArgumentOutOfRangeException(nameof(scope), scope, "Unknown data scope."),
    };
}
