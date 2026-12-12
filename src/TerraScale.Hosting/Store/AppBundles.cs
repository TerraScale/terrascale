using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Hosting;

public sealed class AppBundles(DocumentEngine engine, HostingDatabase database)
{
    public static string Digest(ReadOnlySpan<byte> component) =>
        Convert.ToHexStringLower(SHA256.HashData(component));

    internal static byte[]? Unpack(byte[] package)
    {
        if (package is not { Length: > 0 and <= HostingLimits.MaxPackageBytes })
        {
            return null;
        }
        if (package.AsSpan().StartsWith("\0asm"u8))
        {
            return package;
        }
        if (package.Length < 18 || package[0] != 0x1f || package[1] != 0x8b)
        {
            return null;
        }

        var size = BinaryPrimitives.ReadInt32LittleEndian(package.AsSpan(^4));
        if (size is < 8 or > HostingLimits.MaxComponentBytes)
        {
            return null;
        }
        try
        {
            using var input = new MemoryStream(package, writable: false);
            using var archive = new GZipStream(input, CompressionMode.Decompress);
            var component = new byte[size];
            return archive.ReadAtLeast(component, size, throwOnEndOfStream: false) == size && archive.ReadByte() == -1
                && component.AsSpan().StartsWith("\0asm"u8) ? component : null;
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    internal async ValueTask<HostingResult> PutAsync(AppKey key, string version, byte[] component, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (component is not { Length: > 0 and <= HostingLimits.MaxPackageBytes } || !AppOrigins.IsValidVersion(version))
        {
            return HostingError.Invalid("The component size or version is invalid.");
        }

        var payload = JsonSerializer.SerializeToElement(new
        {
            project_id = key.ProjectId,
            app_id = key.Id,
            component,
        }, HostingJson.Options);
        var inserted = await engine.InsertDocumentAsync(
            database.DatabaseKey, HostingSchema.Releases, payload, ReleaseId(key, version), cancellationToken);
        return inserted switch
        {
            StoredDocument => new HostingSuccess(),
            UniqueConstraintFailure => (await GetAsync(key, version, cancellationToken)) switch
            {
                byte[] => new HostingSuccess(),
                HostingError error => error,
            },
            CollectionNotFound or DocumentNotFound or EngineValidationFailure or ForeignKeyFailure or StorageFailure => HostingError.Storage(),
        };
    }

    public async ValueTask<AppBytesResult> GetAsync(AppKey key, string version, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        var found = await engine.GetDocumentAsync(
            database.DatabaseKey, HostingSchema.Releases, ReleaseId(key, version), cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument document => Read(document, key, version),
            DocumentNotFound => HostingError.Missing(),
            CollectionNotFound or EngineValidationFailure or StorageFailure => HostingError.Storage(),
        };
    }

    public async ValueTask<HostingResult> DeleteAsync(AppKey key, string version, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        var deleted = await engine.DeleteDocumentAsync(
            database.DatabaseKey, HostingSchema.Releases, ReleaseId(key, version), cancellationToken);
        return deleted switch
        {
            DocumentDeleted or DocumentNotFound => new HostingSuccess(),
            CollectionNotFound or ForeignKeyFailure or StorageFailure => HostingError.Storage(),
        };
    }

    private static string ReleaseId(AppKey key, string version) => $"{key.Id}_{version}";

    private static AppBytesResult Read(StoredDocument document, AppKey key, string version)
    {
        if (!document.Data.TryGetValue("project_id", out var project) || project.ValueKind != JsonValueKind.String
            || !project.ValueEquals(key.ProjectId)
            || !document.Data.TryGetValue("app_id", out var app) || app.ValueKind != JsonValueKind.String
            || !app.ValueEquals(key.Id)
            || !document.Data.TryGetValue("component", out var encoded) || encoded.ValueKind != JsonValueKind.String
            || !encoded.TryGetBytesFromBase64(out var package)
            || Unpack(package) is not { } component
            || Digest(component) != version)
        {
            return HostingError.Storage();
        }

        return component;
    }
}
