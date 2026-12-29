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
        writer.WriteString("instances", manifest.Instances switch
        {
            AppInstances.Fresh => "fresh",
            AppInstances.Reuse => "reuse",
            _ => throw new ArgumentOutOfRangeException(nameof(manifest), manifest.Instances, "Unknown instance mode."),
        });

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
        writer.WriteEndObject();
    }

    private static string FormatAccess(AppAccess access) => access switch
    {
        AppAccess.Read => "read",
        AppAccess.Write => "write",
        _ => throw new ArgumentOutOfRangeException(nameof(access), access, "Unknown access mode."),
    };
}
