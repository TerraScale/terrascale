using System.Security.Cryptography;
using TerraScale.Engine.Storage;

namespace TerraScale.Server.Infrastructure;

public readonly record struct StoredBlob(string Key, long SizeBytes, string ContentType, string Sha256, Stream Content);

public readonly record struct BlobWritten(string Key, long SizeBytes, string Sha256);

public readonly record struct BlobNotFound(string Key);

public readonly record struct BlobInvalidKey(string Message);

public readonly record struct BlobIoFailure(string Message);

public readonly record struct BlobTooLarge(long MaxBytes);

public readonly union WriteBlobOutcome(BlobWritten, BlobInvalidKey, BlobIoFailure);

public readonly union LimitedWriteBlobOutcome(BlobWritten, BlobTooLarge, BlobInvalidKey, BlobIoFailure);

public readonly union ReadBlobOutcome(Stream, BlobNotFound, BlobInvalidKey, BlobIoFailure);

public readonly record struct OpenedBlob(Stream Content, long Length, byte[] Head);

public readonly union OpenBlobOutcome(OpenedBlob, BlobNotFound, BlobInvalidKey, BlobIoFailure);

public readonly record struct StagedBlob(string Path, long SizeBytes, string Sha256);

public readonly union StageBlobOutcome(StagedBlob, BlobTooLarge, BlobInvalidKey, BlobIoFailure);

public readonly record struct BlobBackup(string Path, long SizeBytes);

public readonly record struct BlobAbsent(string Key);

public readonly union BackupBlobOutcome(BlobBackup, BlobAbsent, BlobInvalidKey, BlobIoFailure);

public readonly record struct BlobPromoted(string Key, long SizeBytes);

public readonly union PromoteBlobOutcome(BlobPromoted, BlobInvalidKey, BlobIoFailure);

public sealed class FileBlobStore(ServerConfig config, TimeProvider timeProvider) : IDisposable
{
    private const int CopyBufferBytes = 81920;

    private readonly string _root = Path.Combine(config.DataDirectory, "files");
    private readonly KeyedGatePool _objectGates = new();

    public void Dispose() => _objectGates.Dispose();

    public ValueTask<GateLease> AcquireObjectGateAsync(string projectId, string bucket, string key, CancellationToken cancellationToken) =>
        _objectGates.AcquireAsync($"{projectId}/{bucket}/{key}", cancellationToken);

    public async ValueTask<WriteBlobOutcome> WriteAsync(
        string projectId,
        string bucket,
        string key,
        Stream content,
        CancellationToken cancellationToken)
    {
        var written = await WriteCoreAsync(projectId, bucket, key, content, long.MaxValue, cancellationToken);
        return written switch
        {
            BlobWritten ok => ok,
            BlobTooLarge tooLarge => new BlobIoFailure($"Object exceeds {tooLarge.MaxBytes} bytes."),
            BlobInvalidKey invalid => invalid,
            BlobIoFailure io => io,
        };
    }

    public ValueTask<LimitedWriteBlobOutcome> WriteLimitedAsync(
        string projectId,
        string bucket,
        string key,
        Stream content,
        long maxBytes,
        CancellationToken cancellationToken) =>
        WriteCoreAsync(projectId, bucket, key, content, Math.Max(0L, maxBytes), cancellationToken);

    private async ValueTask<LimitedWriteBlobOutcome> WriteCoreAsync(
        string projectId,
        string bucket,
        string key,
        Stream content,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        var staged = await StageAsync(projectId, bucket, key, content, maxBytes, cancellationToken);
        return staged switch
        {
            StagedBlob blob => Promote(projectId, bucket, key, blob) switch
            {
                BlobPromoted => new BlobWritten(key, blob.SizeBytes, blob.Sha256),
                BlobInvalidKey invalid => invalid,
                BlobIoFailure io => io,
            },
            BlobTooLarge tooLarge => tooLarge,
            BlobInvalidKey invalid => invalid,
            BlobIoFailure io => io,
        };
    }

    public async ValueTask<StageBlobOutcome> StageAsync(
        string projectId,
        string bucket,
        string key,
        Stream content,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (!TryResolvePath(projectId, bucket, key, out var path))
        {
            return new BlobInvalidKey("Invalid object key.");
        }

        var tempPath = TempPathFor(path, "stage");
        var keep = false;
        try
        {
            if (Path.GetDirectoryName(path) is { } dir)
            {
                Directory.CreateDirectory(dir);
            }

            long totalBytes = 0;
            await using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, CopyBufferBytes, useAsync: true))
            using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                var buffer = new byte[CopyBufferBytes];
                int read;
                while ((read = await content.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    if (read > maxBytes - totalBytes)
                    {
                        return new BlobTooLarge(maxBytes);
                    }

                    totalBytes += read;
                    await fs.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    sha.AppendData(buffer, 0, read);
                }

                await fs.FlushAsync(cancellationToken);
                keep = true;
                return new StagedBlob(tempPath, totalBytes, Convert.ToHexStringLower(sha.GetCurrentHash()));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new BlobIoFailure(ex.Message);
        }
        finally
        {
            if (!keep)
            {
                DeleteTempQuietly(tempPath);
            }
        }
    }

    public PromoteBlobOutcome Promote(string projectId, string bucket, string key, StagedBlob staged)
    {
        if (!TryResolvePath(projectId, bucket, key, out var path) || !IsTempFor(path, staged.Path))
        {
            DeleteTempQuietly(staged.Path);
            return new BlobInvalidKey("Invalid object key.");
        }

        try
        {
            File.Move(staged.Path, path, overwrite: true);
            return new BlobPromoted(key, staged.SizeBytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DeleteTempQuietly(staged.Path);
            return new BlobIoFailure(ex.Message);
        }
    }

    public PromoteBlobOutcome Restore(string projectId, string bucket, string key, BlobBackup backup) =>
        Promote(projectId, bucket, key, new StagedBlob(backup.Path, backup.SizeBytes, string.Empty));

    public bool Exists(string projectId, string bucket, string key) =>
        TryResolvePath(projectId, bucket, key, out var path) && File.Exists(path);

    public async ValueTask<BackupBlobOutcome> BackupAsync(string projectId, string bucket, string key, CancellationToken cancellationToken)
    {
        if (!TryResolvePath(projectId, bucket, key, out var path))
        {
            return new BlobInvalidKey("Invalid object key.");
        }

        if (!File.Exists(path))
        {
            return new BlobAbsent(key);
        }

        var backupPath = TempPathFor(path, "bak");
        var keep = false;
        try
        {
            await using (var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, CopyBufferBytes, useAsync: true))
            await using (var target = new FileStream(backupPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, CopyBufferBytes, useAsync: true))
            {
                await source.CopyToAsync(target, CopyBufferBytes, cancellationToken);
                await target.FlushAsync(cancellationToken);
                keep = true;
                return new BlobBackup(backupPath, target.Length);
            }
        }
        catch (FileNotFoundException)
        {
            return new BlobAbsent(key);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new BlobIoFailure(ex.Message);
        }
        finally
        {
            if (!keep)
            {
                DeleteTempQuietly(backupPath);
            }
        }
    }

    public static Stream OpenTemp(string tempPath) =>
        new FileStream(tempPath, FileMode.Open, FileAccess.Read, FileShare.Read, CopyBufferBytes, useAsync: true);

    public static void DiscardTemp(string tempPath) => DeleteTempQuietly(tempPath);

    private string TempPathFor(string path, string kind) =>
        $"{path}.{Ulid.NewUlid(timeProvider.GetUtcNow())}.{kind}.tmp";

    private static bool IsTempFor(string path, string tempPath) =>
        tempPath.StartsWith(path + ".", StringComparison.Ordinal)
        && tempPath.EndsWith(".tmp", StringComparison.Ordinal)
        && string.Equals(Path.GetDirectoryName(tempPath), Path.GetDirectoryName(path), StringComparison.Ordinal);

    public async ValueTask<OpenBlobOutcome> OpenReadWithHeadAsync(
        string projectId,
        string bucket,
        string key,
        int headLength,
        CancellationToken cancellationToken)
    {
        if (!TryResolvePath(projectId, bucket, key, out var path))
        {
            return new BlobInvalidKey("Invalid object key.");
        }
        if (!File.Exists(path))
        {
            return new BlobNotFound(key);
        }

        FileStream? stream = null;
        try
        {
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
            var length = stream.Length;
            var head = new byte[(int)Math.Min(headLength, length)];
            await stream.ReadExactlyAsync(head, cancellationToken);
            stream.Position = 0;
            var opened = new OpenedBlob(stream, length, head);
            stream = null;
            return opened;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new BlobIoFailure(ex.Message);
        }
        finally
        {
            if (stream is not null)
            {
                await stream.DisposeAsync();
            }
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
        if (TryResolveBucketDirectory(projectId, bucket, out var bucketRoot) && Directory.Exists(bucketRoot))
        {
            Directory.Delete(bucketRoot, recursive: true);
        }
    }

    public void DeleteProject(string projectId)
    {
        if (!IsSafeSegment(projectId))
        {
            return;
        }

        var baseRoot = Path.GetFullPath(_root);
        var projectRoot = Path.GetFullPath(Path.Combine(baseRoot, projectId));
        if (projectRoot.StartsWith(baseRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal) && Directory.Exists(projectRoot))
        {
            Directory.Delete(projectRoot, recursive: true);
        }
    }

    private static void DeleteTempQuietly(string tempPath)
    {
        try
        {
            File.Delete(tempPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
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

        if (!TryResolveBucketDirectory(projectId, bucket, out var bucketDir))
        {
            return false;
        }

        var candidate = Path.GetFullPath(Path.Combine(bucketDir, normalized));
        if (!candidate.StartsWith(bucketDir + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            return false;
        }

        fullPath = candidate;
        return true;
    }

    private bool TryResolveBucketDirectory(string projectId, string bucket, out string bucketDir)
    {
        bucketDir = string.Empty;
        if (!IsSafeSegment(projectId) || !IsSafeSegment(bucket))
        {
            return false;
        }

        var baseRoot = Path.GetFullPath(_root);
        var candidate = Path.GetFullPath(Path.Combine(baseRoot, projectId, bucket));
        if (!candidate.StartsWith(baseRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            return false;
        }

        bucketDir = candidate;
        return true;
    }

    private static bool IsSafeSegment(string segment) =>
        !string.IsNullOrWhiteSpace(segment)
        && segment is not ("." or "..")
        && segment.AsSpan().IndexOfAny('/', '\\', '\0') < 0;
}
