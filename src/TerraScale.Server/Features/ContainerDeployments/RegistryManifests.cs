using TerraScale.Server.Infrastructure;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TerraScale.Server.Features.ContainerDeployments;

internal sealed record RegistryFailure(int Status, string Code, string Message)
{
    internal static readonly RegistryFailure UnknownUpload = new(404, "BLOB_UPLOAD_UNKNOWN", "Upload not found.");
    internal static readonly RegistryFailure UnknownManifest = new(404, "MANIFEST_UNKNOWN", "Image not found.");
    internal static readonly RegistryFailure InvalidManifest = new(400, "MANIFEST_INVALID", "Supply a single OCI or Docker schema 2 image manifest.");
    internal static readonly RegistryFailure Digest = new(400, "DIGEST_INVALID", "The SHA-256 digest is invalid or does not match the content.");
    internal static readonly RegistryFailure Full = new(429, "TOOMANYREQUESTS", "The repository reached its storage or object limit.");
    internal static readonly RegistryFailure QuotaExceeded = new(429, "TOOMANYREQUESTS", "The project storage quota has been reached.");
    internal static readonly RegistryFailure DiskFull = new(507, "INSUFFICIENT_STORAGE", "The registry node reached its free disk floor.");

    internal IResult Result() => Results.Json(new { errors = new[] { new { Code, Message } } }, ServerJson.Options, statusCode: Status);
}

internal sealed record ImagePart(string Digest, long Size);
internal sealed record RegistryImage(string MediaType, long Size, List<ImagePart> Parts);
internal sealed record PublishedImage(string Digest);
internal readonly union PublishOutcome(PublishedImage, RegistryFailure);

internal sealed partial class ImageRepository
{
    internal static bool IsTag(string value) => TagPattern().IsMatch(value);

    private static RegistryImage? Parse(byte[] bytes)
    {
        try
        {
            using var json = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 20, AllowDuplicateProperties = false });
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("schemaVersion", out var version)
                || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var v) || v != 2
                || Text(root, "mediaType") is not ("application/vnd.oci.image.manifest.v1+json" or "application/vnd.docker.distribution.manifest.v2+json")
                || !root.TryGetProperty("config", out var config) || Part(config, true) is not { } configuration
                || !root.TryGetProperty("layers", out var layers) || layers.ValueKind != JsonValueKind.Array || layers.GetArrayLength() > 128)
            {
                return null;
            }

            var parts = new List<ImagePart> { configuration };
            long size = bytes.Length + configuration.Size;
            foreach (var layer in layers.EnumerateArray())
            {
                if (Part(layer, false) is not { } item || item.Size > long.MaxValue - size)
                {
                    return null;
                }
                parts.Add(item);
                size += item.Size;
            }
            return new RegistryImage(Text(root, "mediaType")!, size, parts);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static ImagePart? Part(JsonElement item, bool config)
    {
        if (item.ValueKind != JsonValueKind.Object || item.TryGetProperty("urls", out _) || item.TryGetProperty("data", out _)
            || Text(item, "digest") is not { } digest || !IsDigest(digest)
            || !item.TryGetProperty("size", out var size) || size.ValueKind != JsonValueKind.Number
            || !size.TryGetInt64(out var length) || length < 0 || length > long.MaxValue - 2_097_152)
        {
            return null;
        }

        var type = Text(item, "mediaType");
        var supported = config
            ? type is "application/vnd.oci.image.config.v1+json" or "application/vnd.docker.container.image.v1+json"
            : type is "application/vnd.oci.image.layer.v1.tar" or "application/vnd.oci.image.layer.v1.tar+gzip"
                or "application/vnd.oci.image.layer.v1.tar+zstd" or "application/vnd.docker.image.rootfs.diff.tar"
                or "application/vnd.docker.image.rootfs.diff.tar.gzip";
        return supported ? new ImagePart(digest, length) : null;
    }

    private RegistryImage? Describe(string digest) => HasManifest(digest) ? Parse(File.ReadAllBytes(Manifest(digest))) : null;

    internal IResult Read(string reference, bool manifest, HttpResponse response)
    {
        var digest = reference;
        if (manifest && IsTag(reference) && File.Exists(Tag(reference)))
        {
            digest = File.ReadAllText(Tag(reference));
        }

        if (!IsDigest(digest) || !File.Exists(manifest ? Manifest(digest) : Blob(digest)))
        {
            return (manifest ? RegistryFailure.UnknownManifest : new RegistryFailure(404, "BLOB_UNKNOWN", "Layer not found.")).Result();
        }

        response.Headers["Docker-Content-Digest"] = digest;
        response.Headers.ETag = $"\"{digest}\"";
        if (!manifest)
        {
            return Results.File(Blob(digest), "application/octet-stream", enableRangeProcessing: true);
        }

        var bytes = File.ReadAllBytes(Manifest(digest));
        return Parse(bytes) is { } image ? Results.Bytes(bytes, image.MediaType) : RegistryFailure.InvalidManifest.Result();
    }

    internal async ValueTask<PublishOutcome> PublishAsync(
        string reference,
        byte[] bytes,
        string? type,
        string ownerId,
        TerraScale.Server.Features.Billing.BillingStore? billing,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (Parse(bytes) is not { } image || image.MediaType != type?.Split(';')[0].Trim())
        {
            return RegistryFailure.InvalidManifest;
        }

        var digest = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes));
        var tag = IsTag(reference);
        if (!tag && reference != digest)
        {
            return RegistryFailure.Digest;
        }

        Sweep(now, force: false);
        if (image.Parts.Any(part => new FileInfo(Blob(part.Digest)) is not { Exists: true } file || file.Length != part.Size))
        {
            return new RegistryFailure(400, "MANIFEST_BLOB_UNKNOWN", "Upload every referenced blob with its declared size first.");
        }

        var manifestPath = Manifest(digest);
        var create = !File.Exists(manifestPath);
        TerraScale.Server.Features.Billing.StorageReservation? reservation = null;
        if (create)
        {
            if (!HasDiskSpace(bytes.Length))
            {
                return RegistryFailure.DiskFull;
            }

            if (billing is not null)
            {
                var quota = await billing.ReserveStorageAsync(ownerId, projectId, bytes.Length, 0, ct);
                if (quota is TerraScale.Server.Features.Billing.StorageReservation granted)
                {
                    reservation = granted;
                }
                else
                {
                    return RegistryFailure.QuotaExceeded;
                }
            }
        }

        try
        {
            lock (gate)
            {
                create = !HasManifest(digest);
                var addTag = tag && !File.Exists(Tag(reference));
                if ((create && bytes.Length > limit - occupied) || objects + (create ? 1 : 0) + (addTag ? 1 : 0) > MaximumObjects
                    || (addTag && Directory.EnumerateFiles(root, "t-*").Take(256).Count() >= 256))
                {
                    return RegistryFailure.Full;
                }

                if (create)
                {
                    AtomicWrite(manifestPath, bytes);
                    stored += bytes.Length;
                    occupied += bytes.Length;
                    objects++;
                }

                if (tag)
                {
                    var tagPath = Tag(reference);
                    if (!addTag && File.Exists(tagPath))
                    {
                        var previous = File.ReadAllText(tagPath).Trim();
                        if (!string.Equals(previous, digest, StringComparison.Ordinal) && IsDigest(previous) && File.Exists(Manifest(previous)))
                        {
                            File.SetLastWriteTimeUtc(Manifest(previous), now.UtcDateTime);
                        }
                    }

                    AtomicWrite(tagPath, System.Text.Encoding.ASCII.GetBytes(digest));
                    if (addTag)
                    {
                        objects++;
                    }
                }
            }
        }
        finally
        {
            if (create)
            {
                InvalidateBytes();
                billing?.InvalidateProjectStorageQuota(ownerId, projectId);
            }

            reservation?.Dispose();
        }

        return new PublishedImage(digest);
    }

    private void AtomicWrite(string path, byte[] bytes)
    {
        var temp = Path.Combine(root, "tmp-" + Guid.NewGuid().ToString("N"));
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    [GeneratedRegex("^[a-zA-Z0-9_][a-zA-Z0-9._-]{0,127}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex TagPattern();
}
