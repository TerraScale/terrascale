using System.Buffers;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace TerraScale.Hosting;

public static class AppReleaseDigest
{
    private static readonly byte[] CoreWasmMagic = [0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00];

    private static readonly JsonWriterOptions CanonicalOptions = new()
    {
        Indented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static bool HasCoreWasmMagic(ReadOnlySpan<byte> header) =>
        header.Length >= CoreWasmMagic.Length && header[..CoreWasmMagic.Length].SequenceEqual(CoreWasmMagic);

    public static string ComputeVersion(string moduleSha256, JsonElement manifest, IReadOnlyList<AppAssetEntry> assets)
    {
        ArgumentNullException.ThrowIfNull(moduleSha256);
        ArgumentNullException.ThrowIfNull(assets);

        var sorted = assets.Count <= 1
            ? assets
            : assets.OrderBy(static item => item.Path, StringComparer.Ordinal).ToArray();

        var buffer = new ArrayBufferWriter<byte>(512);
        using (var writer = new Utf8JsonWriter(buffer, CanonicalOptions))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("assets");
            writer.WriteStartArray();
            for (var i = 0; i < sorted.Count; i++)
            {
                var asset = sorted[i];
                writer.WriteStartObject();
                writer.WriteNumber("bytes", asset.Bytes);
                writer.WriteString("contentType", asset.ContentType);
                writer.WriteString("path", asset.Path);
                writer.WriteString("sha256", asset.Sha256);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WritePropertyName("manifest");
            WriteCanonicalElement(writer, manifest);
            writer.WriteString("module", moduleSha256);
            writer.WriteEndObject();
        }

        return Convert.ToHexStringLower(SHA256.HashData(buffer.WrittenSpan));
    }

    public static (AppAssetEntry[] Sorted, long TotalBytes, HostingError? Error) ValidateAssets(IReadOnlyList<AppAssetEntry>? assets)
    {
        if (assets is null || assets.Count == 0)
        {
            return ([], 0, null);
        }

        if (assets.Count > AppPlatformLimits.MaxAssets)
        {
            return ([], 0, HostingError.Invalid($"A release may contain at most {AppPlatformLimits.MaxAssets} assets."));
        }

        var sorted = new AppAssetEntry[assets.Count];
        long totalBytes = 0;
        for (var i = 0; i < assets.Count; i++)
        {
            var asset = assets[i];
            if (asset is null)
            {
                return ([], 0, HostingError.Invalid("Asset entries must not be null."));
            }

            if (!IsValidAssetPath(asset.Path))
            {
                return ([], 0, HostingError.Invalid($"Invalid asset path '{asset.Path}'."));
            }

            if (!AppOrigins.IsValidVersion(asset.Sha256))
            {
                return ([], 0, HostingError.Invalid($"Asset '{asset.Path}' must have a lowercase SHA-256 digest."));
            }

            if (!IsValidContentType(asset.ContentType))
            {
                return ([], 0, HostingError.Invalid($"Asset '{asset.Path}' has an invalid content type."));
            }

            if (asset.Bytes < 0 || asset.Bytes > AppPlatformLimits.MaxAssetBundleBytes || totalBytes > AppPlatformLimits.MaxAssetBundleBytes - asset.Bytes)
            {
                return ([], 0, HostingError.Invalid($"Total asset size must not exceed {AppPlatformLimits.MaxAssetBundleBytes} bytes."));
            }

            totalBytes += asset.Bytes;
            sorted[i] = asset;
        }

        Array.Sort(sorted, static (left, right) => string.CompareOrdinal(left.Path, right.Path));
        for (var i = 1; i < sorted.Length; i++)
        {
            if (string.Equals(sorted[i - 1].Path, sorted[i].Path, StringComparison.Ordinal))
            {
                return ([], 0, HostingError.Invalid($"Duplicate asset path '{sorted[i].Path}'."));
            }
        }

        return (sorted, totalBytes, null);
    }

    public static bool IsValidAssetPath(string? path)
    {
        if (path is not { Length: > 0 and <= AppReleaseLimits.MaxAssetPathLength })
        {
            return false;
        }

        if (path[0] == '/' || path[^1] == '/')
        {
            return false;
        }

        for (var i = 0; i < path.Length; i++)
        {
            var c = path[i];
            if (c < 0x20 || c == 0x7f || c is '\\' or '?' or '#' or '%' or ':')
            {
                return false;
            }
        }

        var depth = 0;
        var span = path.AsSpan();
        foreach (var range in span.Split('/'))
        {
            var segment = span[range];
            if (++depth > AppReleaseLimits.MaxAssetDepth || segment.Length == 0)
            {
                return false;
            }

            if (segment is "." or "..")
            {
                return false;
            }

            if (segment[^1] is ' ' or '.')
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsValidContentType(string? contentType)
    {
        if (contentType is not { Length: > 0 and <= AppReleaseLimits.MaxContentTypeLength })
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(contentType))
        {
            return false;
        }

        for (var i = 0; i < contentType.Length; i++)
        {
            var c = contentType[i];
            if (c < 0x20 || c == 0x7f)
            {
                return false;
            }
        }

        return true;
    }

    public static (byte[] Bytes, string Sha256) SerializeAssetIndex(IReadOnlyList<AppAssetEntry> sortedAssets)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(sortedAssets, HostingJson.Options);
        return (bytes, Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }

    public static AppAssetIndexResult DeserializeAssetIndex(ReadOnlySpan<byte> bytes, string expectedSha256)
    {
        if (bytes.Length > AppReleaseLimits.MaxAssetIndexBytes)
        {
            return HostingError.Storage();
        }

        var actual = Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (!string.Equals(actual, expectedSha256, StringComparison.Ordinal))
        {
            return HostingError.Storage();
        }

        try
        {
            var entries = JsonSerializer.Deserialize<AppAssetEntry[]>(bytes, HostingJson.Options);
            if (entries is null)
            {
                return HostingError.Storage();
            }

            var (_, _, error) = ValidateAssets(entries);
            return error is not null ? HostingError.Storage() : entries;
        }
        catch (JsonException)
        {
            return HostingError.Storage();
        }
    }

    private static void WriteCanonicalElement(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                var properties = element.EnumerateObject()
                    .OrderBy(static property => property.Name, StringComparer.Ordinal)
                    .ToArray();
                for (var i = 0; i < properties.Length; i++)
                {
                    writer.WritePropertyName(properties[i].Name);
                    WriteCanonicalElement(writer, properties[i].Value);
                }
                writer.WriteEndObject();
                break;

            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteCanonicalElement(writer, item);
                }
                writer.WriteEndArray();
                break;

            case JsonValueKind.String:
                writer.WriteStringValue(element.GetString());
                break;

            case JsonValueKind.Number:
                if (element.TryGetInt64(out var integer))
                {
                    writer.WriteNumberValue(integer);
                }
                else
                {
                    writer.WriteRawValue(element.GetRawText(), skipInputValidation: true);
                }
                break;

            case JsonValueKind.True:
                writer.WriteBooleanValue(true);
                break;

            case JsonValueKind.False:
                writer.WriteBooleanValue(false);
                break;

            default:
                writer.WriteNullValue();
                break;
        }
    }
}
