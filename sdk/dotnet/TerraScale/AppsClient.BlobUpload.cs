using System.Buffers;
using System.Collections.Frozen;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace TerraScale;

public sealed partial class AppsClient
{
    private const long MaxAssetBundleBytes = 128L * 1024 * 1024;
    private const int MaxAssets = 10_000;
    private const int MissingBatchSize = 1000;
    private const int UploadChunkBytes = 64 * 1024;
    private static readonly MediaTypeHeaderValue OctetStreamType = new("application/octet-stream");

    private static readonly FrozenDictionary<string, string> ContentTypes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        [".html"] = "text/html; charset=utf-8",
        [".htm"] = "text/html; charset=utf-8",
        [".css"] = "text/css; charset=utf-8",
        [".js"] = "application/javascript; charset=utf-8",
        [".mjs"] = "application/javascript; charset=utf-8",
        [".json"] = "application/json; charset=utf-8",
        [".webmanifest"] = "application/manifest+json; charset=utf-8",
        [".map"] = "application/json; charset=utf-8",
        [".wasm"] = "application/wasm",
        [".svg"] = "image/svg+xml",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
        [".avif"] = "image/avif",
        [".ico"] = "image/x-icon",
        [".woff"] = "font/woff",
        [".woff2"] = "font/woff2",
        [".ttf"] = "font/ttf",
        [".otf"] = "font/otf",
        [".txt"] = "text/plain; charset=utf-8",
        [".xml"] = "application/xml; charset=utf-8",
        [".pdf"] = "application/pdf",
        [".mp4"] = "video/mp4",
        [".webm"] = "video/webm",
        [".mp3"] = "audio/mpeg",
        [".wav"] = "audio/wav",
        [".gz"] = "application/gzip",
        [".br"] = "application/octet-stream",
        [".zst"] = "application/zstd",
        [".zip"] = "application/zip",
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> AlreadyCompressedExtensions = FrozenSet.Create(
        StringComparer.OrdinalIgnoreCase,
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".avif", ".woff", ".woff2",
        ".mp4", ".webm", ".mp3", ".gz", ".br", ".zst", ".zip");

    private static async Task<ApiFailure?> HashDirectoryAssetsAsync(
        string root,
        string assetsDir,
        bool? compressOverride,
        Dictionary<string, LocalBlob> uploads,
        List<AppAssetEntry> assets,
        IProgress<AppDeployProgress>? progress,
        CancellationToken cancellationToken)
    {
        long totalAssetBytes = 0;
        var rootPrefix = EnsureTrailingSeparator(root);
        var files = Directory.EnumerateFiles(assetsDir, "*", SearchOption.AllDirectories)
            .OrderBy(static path => path, StringComparer.Ordinal)
            .ToArray();

        if (files.Length > MaxAssets)
        {
            return InvalidDeploy($"A release may contain at most {MaxAssets} assets.");
        }

        for (var i = 0; i < files.Length; i++)
        {
            var file = files[i];
            if (!IsInsideRoot(file, rootPrefix))
            {
                return InvalidDeploy($"Asset '{file}' resolves outside the app directory.");
            }

            var relative = Path.GetRelativePath(assetsDir, file).Replace('\\', '/');
            var info = new FileInfo(file);
            if (info.Length < 0 || totalAssetBytes > MaxAssetBundleBytes - info.Length)
            {
                return InvalidDeploy($"Total asset size must not exceed {MaxAssetBundleBytes} bytes.");
            }

            totalAssetBytes += info.Length;
            progress?.Report(new AppDeployProgress(AppDeployStage.Hashing, 0, 0, totalAssetBytes, 0, relative));

            string sha256;
            try
            {
                await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, UploadChunkBytes, useAsync: true);
                sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return InvalidDeploy($"Could not read asset '{relative}': {ex.Message}");
            }

            var ext = Path.GetExtension(file);
            var contentType = ContentTypes.TryGetValue(ext, out var known) ? known : "application/octet-stream";
            var compress = compressOverride ?? !AlreadyCompressedExtensions.Contains(ext);
            assets.Add(new AppAssetEntry(relative, sha256, contentType, info.Length));
            uploads.TryAdd(sha256, new LocalBlob(sha256, file, info.Length, compress, relative));
        }

        return null;
    }

    private static async Task<(List<string> Missing, ApiFailure? Failure)> FindMissingAsync(
        string[] digests,
        Func<IReadOnlyList<string>, CancellationToken, Task<MissingBlobsOutcome>> checkBatch,
        IProgress<AppDeployProgress>? progress,
        CancellationToken cancellationToken)
    {
        progress?.Report(new AppDeployProgress(AppDeployStage.CheckingBlobs, digests.Length, 0, 0, 0));
        var missing = new List<string>();
        for (var offset = 0; offset < digests.Length; offset += MissingBatchSize)
        {
            var count = Math.Min(MissingBatchSize, digests.Length - offset);
            var batch = count == digests.Length ? digests : digests[offset..(offset + count)];
            var outcome = await checkBatch(batch, cancellationToken).ConfigureAwait(false);
            var failure = CollectMissing(outcome, missing);
            if (failure is not null)
            {
                return ([], failure);
            }
        }
        return (missing, null);
    }

    private async Task<ApiFailure?> UploadMissingAsync(
        List<string> missing,
        Dictionary<string, LocalBlob> blobs,
        AppDeployOptions options,
        Func<LocalBlob, Stream, CancellationToken, Task<UploadAppBlobOutcome>> uploadOne,
        IProgress<AppDeployProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (missing.Count == 0)
        {
            return null;
        }

        long totalBytes = 0;
        for (var i = 0; i < missing.Count; i++)
        {
            if (blobs.TryGetValue(missing[i], out var item))
            {
                totalBytes += item.Bytes;
            }
        }

        var maxConcurrency = Math.Clamp(options.MaxConcurrency, 1, 16);
        var maxAttempts = Math.Max(1, options.MaxUploadAttempts);
        var uploadedCount = 0;
        long uploadedBytes = 0;
        ApiFailure? firstFailure = null;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        try
        {
            await Parallel.ForEachAsync(
                missing,
                new ParallelOptions { MaxDegreeOfParallelism = maxConcurrency, CancellationToken = stop.Token },
                async (digest, ct) =>
                {
                    if (!blobs.TryGetValue(digest, out var blob))
                    {
                        var unknown = (ApiFailure)new UnexpectedResponse(0, ApiErrorCodes.InvalidRequest, $"Server requested unknown blob '{digest}'.");
                        if (Interlocked.CompareExchange(ref firstFailure, unknown, null) is null)
                        {
                            await stop.CancelAsync().ConfigureAwait(false);
                        }
                        return;
                    }

                    var failure = await UploadBlobWithRetryAsync(blob, maxAttempts, uploadOne, ct).ConfigureAwait(false);
                    if (failure is not null)
                    {
                        if (Interlocked.CompareExchange(ref firstFailure, failure, null) is null)
                        {
                            await stop.CancelAsync().ConfigureAwait(false);
                        }
                        return;
                    }

                    var count = Interlocked.Increment(ref uploadedCount);
                    var bytes = Interlocked.Add(ref uploadedBytes, blob.Bytes);
                    progress?.Report(new AppDeployProgress(AppDeployStage.Uploading, missing.Count, count, totalBytes, bytes, blob.DisplayPath));
                }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && firstFailure is not null)
        {
            return firstFailure;
        }

        return firstFailure;
    }

    private async Task<ApiFailure?> UploadBlobWithRetryAsync(
        LocalBlob blob,
        int maxAttempts,
        Func<LocalBlob, Stream, CancellationToken, Task<UploadAppBlobOutcome>> uploadOne,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            UploadAppBlobOutcome outcome;
            try
            {
                await using var stream = new FileStream(blob.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read, UploadChunkBytes, useAsync: true);
                outcome = await uploadOne(blob, stream, cancellationToken).ConfigureAwait(false);
            }
            catch (IOException ex)
            {
                outcome = (ApiFailure)new TransportFailure($"Could not read '{blob.DisplayPath}': {ex.Message}");
            }
            catch (UnauthorizedAccessException ex)
            {
                return new TransportFailure($"Could not read '{blob.DisplayPath}': {ex.Message}");
            }

            if (ExtractUploadFailure(outcome) is not { } failure)
            {
                return null;
            }

            if (attempt >= maxAttempts || !failure.IsRetryable || ApiFailureExtensions.NeverRetryable(failure.Code))
            {
                return failure;
            }

            var delay = failure.RetryAfterSeconds is > 0 and var after
                ? TimeSpan.FromSeconds(Math.Min(after, 5))
                : TimeSpan.FromMilliseconds(Math.Min(2000, 150 * (1 << Math.Clamp(attempt - 1, 0, 6))));
            await Task.Delay(delay, _transport.TimeProvider, cancellationToken).ConfigureAwait(false);
        }
    }

    private static ApiFailure? CollectMissing(MissingBlobsOutcome outcome, List<string> target) => outcome switch
    {
        MissingBlobsResponse response => AddAll(target, response.Missing),
        ApiFailure failure => failure,
    };

    private static ApiFailure? AddAll(List<string> target, IReadOnlyList<string> items)
    {
        for (var i = 0; i < items.Count; i++)
        {
            target.Add(items[i]);
        }
        return null;
    }

    private static ApiFailure? ExtractUploadFailure(UploadAppBlobOutcome outcome) => outcome switch
    {
        AppBlobInfo => null,
        ApiFailure failure => failure,
    };

    private static bool IsInsideRoot(string path, string rootWithSeparator)
    {
        var full = Path.GetFullPath(path);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!full.StartsWith(rootWithSeparator, comparison))
        {
            return false;
        }

        var entry = File.Exists(full) ? (FileSystemInfo)new FileInfo(full) : new DirectoryInfo(full);
        if (entry.ResolveLinkTarget(returnFinalTarget: true) is { } target)
        {
            return target.FullName.StartsWith(rootWithSeparator, comparison);
        }

        return true;
    }

    private static string EnsureTrailingSeparator(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar) ? path : path + Path.DirectorySeparatorChar;

    private static bool IsValidDigest(string? value)
    {
        if (value is not { Length: 64 })
        {
            return false;
        }

        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c is not (>= '0' and <= '9' or >= 'a' and <= 'f'))
            {
                return false;
            }
        }

        return true;
    }

    private static ApiFailure InvalidDeploy(string message) => new ValidationFailed(ApiErrorCodes.ValidationError, message);

    private sealed record LocalBlob(string Sha256, string FilePath, long Bytes, bool Compress, string DisplayPath);

    private sealed class BlobUploadContent : HttpContent
    {
        private readonly string _sha256;
        private readonly Stream _source;
        private readonly long? _totalBytes;
        private readonly bool _compress;
        private readonly IProgress<AppBlobUploadProgress>? _progress;

        public BlobUploadContent(
            string sha256,
            Stream source,
            long? totalBytes,
            bool compress,
            IProgress<AppBlobUploadProgress>? progress)
        {
            _sha256 = sha256;
            _source = source;
            _totalBytes = totalBytes;
            _compress = compress;
            _progress = progress;
            Headers.ContentType = OctetStreamType;
            if (compress)
            {
                Headers.ContentEncoding.Add("gzip");
            }
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(UploadChunkBytes);
            long bytesRead = 0;
            try
            {
                if (_compress)
                {
                    var counter = new CountingStream(stream);
                    using (var gzip = new GZipStream(counter, CompressionLevel.Fastest, leaveOpen: true))
                    {
                        while (true)
                        {
                            var read = await _source.ReadAsync(buffer.AsMemory(0, UploadChunkBytes), cancellationToken).ConfigureAwait(false);
                            if (read == 0)
                            {
                                break;
                            }
                            await gzip.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                            bytesRead += read;
                            _progress?.Report(new AppBlobUploadProgress(_sha256, bytesRead, counter.BytesWritten, _totalBytes));
                        }
                        await gzip.FlushAsync(cancellationToken).ConfigureAwait(false);
                    }
                    _progress?.Report(new AppBlobUploadProgress(_sha256, bytesRead, counter.BytesWritten, _totalBytes));
                }
                else
                {
                    while (true)
                    {
                        var read = await _source.ReadAsync(buffer.AsMemory(0, UploadChunkBytes), cancellationToken).ConfigureAwait(false);
                        if (read == 0)
                        {
                            break;
                        }
                        await stream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        bytesRead += read;
                        _progress?.Report(new AppBlobUploadProgress(_sha256, bytesRead, bytesRead, _totalBytes));
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            if (!_compress && _source.CanSeek)
            {
                length = _source.Length - _source.Position;
                return true;
            }

            length = 0;
            return false;
        }
    }

    private sealed class CountingStream(Stream inner) : Stream
    {
        public long BytesWritten { get; private set; }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override void Write(byte[] buffer, int offset, int count)
        {
            inner.Write(buffer, offset, count);
            BytesWritten += count;
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            inner.Write(buffer);
            BytesWritten += buffer.Length;
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            BytesWritten += buffer.Length;
        }

        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            await inner.WriteAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
            BytesWritten += count;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
