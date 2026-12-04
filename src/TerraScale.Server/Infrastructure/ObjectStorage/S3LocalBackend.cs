using System.Security.Cryptography;
using System.Text.Json;

namespace TerraScale.Server.Infrastructure.ObjectStorage;

public sealed record S3LocalSidecar(
    string ContentType,
    long SizeBytes,
    string Sha256,
    DateTimeOffset LastModified,
    Dictionary<string, string> Metadata);

public sealed class S3LocalBackend
{
    private const int BufferBytes = 81920;
    private const string StagingDirectoryName = ".staging";

    private readonly string _root;
    private readonly string _bucketRoot;
    private readonly string _stagingRoot;
    private readonly string _bucket;
    private readonly TimeProvider _timeProvider;

    public S3LocalBackend(string localDirectory, string bucket, TimeProvider timeProvider)
    {
        ArgumentException.ThrowIfNullOrEmpty(localDirectory);
        if (!S3KeyRules.IsValidBucketName(bucket))
        {
            throw new ArgumentException($"Bucket '{bucket}' is not a valid bucket name.", nameof(bucket));
        }

        _root = Path.GetFullPath(localDirectory);
        _bucket = bucket;
        _bucketRoot = Path.Combine(_root, bucket);
        _stagingRoot = Path.Combine(_root, StagingDirectoryName);
        _timeProvider = timeProvider;
    }

    public string BucketRoot => _bucketRoot;

    public async ValueTask<S3PutOutcome> PutStreamAsync(
        string objectKey,
        Stream content,
        string contentType,
        IReadOnlyDictionary<string, string>? metadata,
        CancellationToken cancellationToken)
    {
        if (!TryResolve(objectKey, out var path, out var reason))
        {
            return S3Error.InvalidKey(reason);
        }

        var stagingPath = NewStagingPath();
        var sidecarStaging = NewStagingPath();
        try
        {
            Directory.CreateDirectory(_stagingRoot);
            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? _bucketRoot);

            long size = 0;
            string sha;
            await using (var output = new FileStream(stagingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferBytes, useAsync: true))
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                var buffer = new byte[BufferBytes];
                int read;
                while ((read = await content.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    size += read;
                }

                await output.FlushAsync(cancellationToken);
                sha = Convert.ToHexStringLower(hash.GetCurrentHash());
            }

            var sidecar = new S3LocalSidecar(
                contentType,
                size,
                sha,
                _timeProvider.GetUtcNow(),
                metadata is null ? [] : new Dictionary<string, string>(metadata, StringComparer.Ordinal));
            await using (var sidecarStream = new FileStream(sidecarStaging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            {
                await JsonSerializer.SerializeAsync(sidecarStream, sidecar, ServerJson.Options, cancellationToken);
            }

            File.Move(stagingPath, path, overwrite: true);
            File.Move(sidecarStaging, SidecarPath(path), overwrite: true);
            return new S3ObjectPut(objectKey, size, QuoteETag(sha), sha);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return S3Error.Io(ex.Message);
        }
        finally
        {
            S3Streams.DeleteQuietly(stagingPath);
            S3Streams.DeleteQuietly(sidecarStaging);
        }
    }

    public async ValueTask<S3GetFileOutcome> GetToFileAsync(
        string objectKey,
        string destinationPath,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        if (!TryResolve(objectKey, out var path, out var reason))
        {
            return S3Error.InvalidKey(reason);
        }

        if (!File.Exists(path))
        {
            return new S3NotFound(objectKey);
        }

        var destination = Path.GetFullPath(destinationPath);
        var tempPath = $"{destination}.{Ulid.NewUlid(_timeProvider.GetUtcNow())}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination) ?? ".");
            await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferBytes, useAsync: true);
            if (input.Length > maxBytes)
            {
                return S3Error.TooLarge(maxBytes);
            }

            var copied = await S3Streams.CopyBoundedAsync(input, tempPath, maxBytes, cancellationToken);
            if (copied is not { } result)
            {
                return S3Error.TooLarge(maxBytes);
            }

            File.Move(tempPath, destination, overwrite: true);
            return new S3ObjectDownloaded(objectKey, destination, result.SizeBytes, QuoteETag(result.Sha256), result.Sha256);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new S3NotFound(objectKey);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return S3Error.Io(ex.Message);
        }
        finally
        {
            S3Streams.DeleteQuietly(tempPath);
        }
    }

    public async ValueTask<S3GetBytesOutcome> GetBytesAsync(string objectKey, long maxBytes, CancellationToken cancellationToken)
    {
        if (!TryResolve(objectKey, out var path, out var reason))
        {
            return S3Error.InvalidKey(reason);
        }

        if (!File.Exists(path))
        {
            return new S3NotFound(objectKey);
        }

        try
        {
            await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferBytes, useAsync: true);
            if (input.Length > maxBytes || input.Length > Array.MaxLength)
            {
                return S3Error.TooLarge(maxBytes);
            }

            var bytes = new byte[input.Length];
            await input.ReadExactlyAsync(bytes, cancellationToken);
            var sidecar = await ReadSidecarAsync(path, cancellationToken);
            return new S3ObjectBytes(
                objectKey,
                bytes,
                sidecar?.ContentType ?? S3Streams.DefaultContentType,
                QuoteETag(sidecar?.Sha256 ?? SigV4Signer.HexSha256(bytes)));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new S3NotFound(objectKey);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return S3Error.Io(ex.Message);
        }
    }

    public async ValueTask<S3HeadOutcome> HeadAsync(string objectKey, CancellationToken cancellationToken)
    {
        if (!TryResolve(objectKey, out var path, out var reason))
        {
            return S3Error.InvalidKey(reason);
        }

        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return new S3NotFound(objectKey);
            }

            var sidecar = await ReadSidecarAsync(path, cancellationToken);
            return new S3ObjectMeta(
                objectKey,
                info.Length,
                sidecar?.ContentType ?? S3Streams.DefaultContentType,
                sidecar is null ? string.Empty : QuoteETag(sidecar.Sha256),
                sidecar?.LastModified ?? new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero),
                sidecar?.Metadata ?? new Dictionary<string, string>(StringComparer.Ordinal));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new S3NotFound(objectKey);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return S3Error.Io(ex.Message);
        }
    }

    public S3DeleteOutcome Delete(string objectKey)
    {
        if (!TryResolve(objectKey, out var path, out var reason))
        {
            return S3Error.InvalidKey(reason);
        }

        try
        {
            File.Delete(path);
            File.Delete(SidecarPath(path));
            return new S3Deleted(objectKey);
        }
        catch (DirectoryNotFoundException)
        {
            return new S3Deleted(objectKey);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return S3Error.Io(ex.Message);
        }
    }

    public S3ListOutcome List(string objectPrefix, int maxKeys)
    {
        if (S3KeyRules.ValidatePrefix(objectPrefix) is { } reason)
        {
            return S3Error.InvalidKey(reason);
        }

        if (!Directory.Exists(_bucketRoot))
        {
            return new S3ObjectList([], false);
        }

        try
        {
            var keys = new List<(string Key, FileInfo Info)>();
            foreach (var file in new DirectoryInfo(_bucketRoot).EnumerateFiles("*", SearchOption.AllDirectories))
            {
                if (file.Name.EndsWith(S3KeyRules.SidecarSuffix, StringComparison.Ordinal))
                {
                    continue;
                }

                var key = Path.GetRelativePath(_bucketRoot, file.FullName).Replace(Path.DirectorySeparatorChar, '/');
                if (key.StartsWith(objectPrefix, StringComparison.Ordinal))
                {
                    keys.Add((key, file));
                }
            }

            keys.Sort(static (left, right) => string.CompareOrdinal(left.Key, right.Key));
            var take = Math.Min(maxKeys, keys.Count);
            var objects = new List<S3ObjectSummary>(take);
            for (var i = 0; i < take; i++)
            {
                var (key, info) = keys[i];
                objects.Add(new S3ObjectSummary(key, info.Length, string.Empty, new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero)));
            }

            return new S3ObjectList(objects, keys.Count > take);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return S3Error.Io(ex.Message);
        }
    }

    public bool TryResolve(string objectKey, out string fullPath, out string reason)
    {
        fullPath = string.Empty;
        if (S3KeyRules.ValidateKey(objectKey) is { } invalid)
        {
            reason = invalid;
            return false;
        }

        var candidate = Path.GetFullPath(Path.Combine(_bucketRoot, objectKey));
        if (!candidate.StartsWith(_bucketRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            reason = $"Object key escapes bucket '{_bucket}'.";
            return false;
        }

        reason = string.Empty;
        fullPath = candidate;
        return true;
    }

    private static string SidecarPath(string objectPath) => objectPath + S3KeyRules.SidecarSuffix;

    private static string QuoteETag(string sha) => $"\"{sha}\"";

    private static async ValueTask<S3LocalSidecar?> ReadSidecarAsync(string objectPath, CancellationToken cancellationToken)
    {
        var sidecarPath = SidecarPath(objectPath);
        if (!File.Exists(sidecarPath))
        {
            return null;
        }

        try
        {
            await using var stream = new FileStream(sidecarPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
            return await JsonSerializer.DeserializeAsync<S3LocalSidecar>(stream, ServerJson.Options, cancellationToken);
        }
        catch (Exception ex) when (ex is JsonException or FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private string NewStagingPath() => Path.Combine(_stagingRoot, $"{Ulid.NewUlid(_timeProvider.GetUtcNow())}.tmp");
}
