using System.Security.Cryptography;

namespace TerraScale.Server.Infrastructure;

public readonly record struct StoredBlob(string Key, long SizeBytes, string ContentType, string Sha256, Stream Content);

public readonly record struct BlobWritten(string Key, long SizeBytes, string Sha256);

public readonly record struct BlobNotFound(string Key);

public readonly record struct BlobInvalidKey(string Message);

public readonly record struct BlobIoFailure(string Message);

public readonly union WriteBlobOutcome(BlobWritten, BlobInvalidKey, BlobIoFailure);

public readonly union ReadBlobOutcome(Stream, BlobNotFound, BlobInvalidKey, BlobIoFailure);

public sealed class FileBlobStore(ServerConfig config)
{
    private readonly string _root = Path.Combine(config.DataDirectory, "files");

    public async ValueTask<WriteBlobOutcome> WriteAsync(
        string projectId,
        string bucket,
        string key,
        Stream content,
        CancellationToken cancellationToken)
    {
        if (!TryResolvePath(projectId, bucket, key, out var path))
        {
            return new BlobInvalidKey("Invalid object key.");
        }

        try
        {
            var dir = Path.GetDirectoryName(path);
            if (dir is not null)
            {
                Directory.CreateDirectory(dir);
            }

            var tempPath = $"{path}.{Ulid.NewUlid()}.tmp";
            long totalBytes = 0;
            string hashHex;
            await using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await content.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    await fs.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    sha.AppendData(buffer, 0, read);
                    totalBytes += read;
                }
                hashHex = Convert.ToHexStringLower(sha.GetCurrentHash());
            }

            File.Move(tempPath, path, overwrite: true);
            return new BlobWritten(key, totalBytes, hashHex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new BlobIoFailure(ex.Message);
        }
    }

    public ReadBlobOutcome OpenRead(string projectId, string bucket, string key)
    {
        if (!TryResolvePath(projectId, bucket, key, out var path))
        {
            return new BlobInvalidKey("Invalid object key.");
        }
        if (!File.Exists(path))
        {
            return new BlobNotFound(key);
        }
        try
        {
            Stream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
            return stream;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new BlobIoFailure(ex.Message);
        }
    }

    public void DeleteObject(string projectId, string bucket, string key)
    {
        if (TryResolvePath(projectId, bucket, key, out var path) && File.Exists(path))
        {
            File.Delete(path);
        }
    }

    public void DeleteBucket(string projectId, string bucket)
    {
        var bucketRoot = Path.GetFullPath(Path.Combine(_root, projectId, bucket));
        var baseRoot = Path.GetFullPath(_root);
        if (bucketRoot.StartsWith(baseRoot, StringComparison.Ordinal) && Directory.Exists(bucketRoot))
        {
            Directory.Delete(bucketRoot, recursive: true);
        }
    }

    private bool TryResolvePath(string projectId, string bucket, string key, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(key) || key.Length > 512 || key.Contains('\0', StringComparison.Ordinal))
        {
            return false;
        }

        var normalized = key.Replace('\\', '/').TrimStart('/');
        var segments = normalized.Split('/');
        for (var i = 0; i < segments.Length; i++)
        {
            if (segments[i] is "" or "." or "..")
            {
                return false;
            }
        }

        var bucketDir = Path.GetFullPath(Path.Combine(_root, projectId, bucket));
        var candidate = Path.GetFullPath(Path.Combine(bucketDir, normalized));
        if (!candidate.StartsWith(bucketDir + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            return false;
        }

        fullPath = candidate;
        return true;
    }
}
