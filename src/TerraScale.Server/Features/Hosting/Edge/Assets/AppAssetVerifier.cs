using System.Buffers;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Edge.Assets;

internal enum AppAssetVerifyStatus
{
    AlreadyVerified,
    VerifiedBuffered,
    VerifiedSpool,
    VerifiedStreamOnly,
    DigestMismatch,
    StorageError,
}

internal sealed class AppAssetVerifyOutcome : IDisposable
{
    public AppAssetVerifyStatus Status { get; }
    public byte[]? Bytes { get; }
    public string? SpoolPath { get; }
    public HostingError? Error { get; }

    private int _disposed;

    public AppAssetVerifyOutcome(AppAssetVerifyStatus status, byte[]? bytes = null, string? spoolPath = null, HostingError? error = null)
    {
        Status = status;
        Bytes = bytes;
        SpoolPath = spoolPath;
        Error = error;
    }

    public Stream? OpenStream() => Status switch
    {
        AppAssetVerifyStatus.VerifiedBuffered => new MemoryStream(Bytes!, writable: false),
        AppAssetVerifyStatus.VerifiedSpool => new FileStream(
            SpoolPath!,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 64 * 1024,
            options: FileOptions.Asynchronous | FileOptions.SequentialScan),
        _ => null,
    };

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0 && SpoolPath is not null)
        {
            try
            {
                File.Delete(SpoolPath);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}

internal sealed class AppAssetVerifier
{
    private const int CopyBufferBytes = 64 * 1024;

    private readonly IAppBlobs _blobs;
    private readonly string _spoolDirectory;
    private readonly int _maxVerifiedDigests;
    private readonly int _maxMemoryVerifyBytes;
    private readonly long _maxSpoolVerifyBytes;

    private readonly Lock _lock = new();
    private readonly Dictionary<string, LinkedListNode<string>> _verified = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _lru = new();
    private readonly ConcurrentDictionary<string, GateSlot> _gates = new(StringComparer.Ordinal);

    public AppAssetVerifier(IAppBlobs blobs, AppAssetOptions options, string spoolDirectory)
    {
        ArgumentNullException.ThrowIfNull(blobs);
        ArgumentNullException.ThrowIfNull(options);
        _blobs = blobs;
        _spoolDirectory = spoolDirectory;
        _maxVerifiedDigests = Math.Max(1, options.MaxVerifiedDigests);
        _maxMemoryVerifyBytes = Math.Max(0, options.MaxMemoryVerifyBytes);
        _maxSpoolVerifyBytes = Math.Max(0, options.MaxSpoolVerifyBytes);
    }

    public bool IsVerified(AppKey key, string sha256)
    {
        var cacheKey = VerifiedKey(key, sha256);
        lock (_lock)
        {
            if (_verified.TryGetValue(cacheKey, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                return true;
            }
        }

        return false;
    }

    public async ValueTask<AppAssetVerifyOutcome> EnsureVerifiedAsync(
        AppKey key,
        AppAssetEntry entry,
        bool needPayload,
        CancellationToken cancellationToken)
    {
        var cacheKey = VerifiedKey(key, entry.Sha256);
        if (IsVerified(key, entry.Sha256))
        {
            return new AppAssetVerifyOutcome(AppAssetVerifyStatus.AlreadyVerified);
        }

        var slot = AcquireGate(cacheKey);
        try
        {
            await slot.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (IsVerified(key, entry.Sha256))
                {
                    return new AppAssetVerifyOutcome(AppAssetVerifyStatus.AlreadyVerified);
                }

                var opened = await _blobs.OpenAsync(key, entry.Sha256, 0, null, cancellationToken).ConfigureAwait(false);
                return opened switch
                {
                    HostingError error => new AppAssetVerifyOutcome(AppAssetVerifyStatus.StorageError, error: error),
                    AppBlobContent content => await VerifyContentAsync(cacheKey, entry, content, needPayload, cancellationToken).ConfigureAwait(false),
                };
            }
            finally
            {
                slot.Gate.Release();
            }
        }
        finally
        {
            ReleaseGate(cacheKey, slot);
        }
    }

    private async ValueTask<AppAssetVerifyOutcome> VerifyContentAsync(
        string cacheKey,
        AppAssetEntry entry,
        AppBlobContent content,
        bool needPayload,
        CancellationToken cancellationToken)
    {
        await using (content.ConfigureAwait(false))
        {
            if (content.Bytes != entry.Bytes)
            {
                return new AppAssetVerifyOutcome(AppAssetVerifyStatus.DigestMismatch);
            }

            return await VerifyStreamAsync(cacheKey, entry, content.Content, needPayload, cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask<AppAssetVerifyOutcome> VerifyStreamAsync(
        string cacheKey,
        AppAssetEntry entry,
        Stream source,
        bool needPayload,
        CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferBytes);
        MemoryStream? memory = null;
        FileStream? spool = null;
        string? spoolPath = null;
        var deleteSpool = false;
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        try
        {
            if (needPayload)
            {
                if (entry.Bytes <= _maxMemoryVerifyBytes)
                {
                    memory = new MemoryStream((int)Math.Max(0, entry.Bytes));
                }
                else if (entry.Bytes <= _maxSpoolVerifyBytes)
                {
                    Directory.CreateDirectory(_spoolDirectory);
                    spoolPath = Path.Combine(_spoolDirectory, $"verify-{Guid.NewGuid():N}.tmp");
                    spool = new FileStream(
                        spoolPath,
                        FileMode.CreateNew,
                        FileAccess.Write,
                        FileShare.None,
                        bufferSize: CopyBufferBytes,
                        options: FileOptions.Asynchronous);
                    deleteSpool = true;
                }
            }

            long totalRead = 0;
            while (true)
            {
                var read = await source.ReadAsync(buffer.AsMemory(0, CopyBufferBytes), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
                if (totalRead > entry.Bytes)
                {
                    return new AppAssetVerifyOutcome(AppAssetVerifyStatus.DigestMismatch);
                }

                hasher.AppendData(buffer, 0, read);
                if (memory is not null)
                {
                    memory.Write(buffer, 0, read);
                }
                else if (spool is not null)
                {
                    await spool.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                }
            }

            if (totalRead != entry.Bytes)
            {
                return new AppAssetVerifyOutcome(AppAssetVerifyStatus.DigestMismatch);
            }

            Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
            hasher.GetHashAndReset(digest);
            var actual = Convert.ToHexStringLower(digest);
            if (!string.Equals(actual, entry.Sha256, StringComparison.Ordinal))
            {
                return new AppAssetVerifyOutcome(AppAssetVerifyStatus.DigestMismatch);
            }

            if (spool is not null)
            {
                await spool.FlushAsync(cancellationToken).ConfigureAwait(false);
                await spool.DisposeAsync().ConfigureAwait(false);
                spool = null;
            }

            MarkVerified(cacheKey);
            if (memory is not null)
            {
                return new AppAssetVerifyOutcome(AppAssetVerifyStatus.VerifiedBuffered, bytes: memory.ToArray());
            }

            if (spoolPath is not null)
            {
                deleteSpool = false;
                return new AppAssetVerifyOutcome(AppAssetVerifyStatus.VerifiedSpool, spoolPath: spoolPath);
            }

            return new AppAssetVerifyOutcome(AppAssetVerifyStatus.VerifiedStreamOnly);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            memory?.Dispose();
            if (spool is not null)
            {
                await spool.DisposeAsync().ConfigureAwait(false);
            }

            if (deleteSpool && spoolPath is not null)
            {
                try
                {
                    File.Delete(spoolPath);
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }
    }

    private void MarkVerified(string cacheKey)
    {
        lock (_lock)
        {
            if (_verified.TryGetValue(cacheKey, out var existing))
            {
                _lru.Remove(existing);
                _lru.AddFirst(existing);
                return;
            }

            var node = new LinkedListNode<string>(cacheKey);
            _verified[cacheKey] = node;
            _lru.AddFirst(node);
            while (_verified.Count > _maxVerifiedDigests && _lru.Last is { } oldest)
            {
                _lru.RemoveLast();
                _verified.Remove(oldest.Value);
            }
        }
    }

    private static string VerifiedKey(AppKey key, string sha256) => $"{key.Id}:{sha256}";

    private GateSlot AcquireGate(string key)
    {
        while (true)
        {
            var slot = _gates.GetOrAdd(key, static _ => new GateSlot());
            if (slot.TryRetain())
            {
                return slot;
            }

            _gates.TryRemove(new KeyValuePair<string, GateSlot>(key, slot));
        }
    }

    private void ReleaseGate(string key, GateSlot slot)
    {
        if (slot.Release())
        {
            _gates.TryRemove(new KeyValuePair<string, GateSlot>(key, slot));
        }
    }

    private sealed class GateSlot : IDisposable
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        private int _refs;

        public void Dispose() => Gate.Dispose();

        public bool TryRetain()
        {
            while (true)
            {
                var current = Volatile.Read(ref _refs);
                if (current < 0)
                {
                    return false;
                }

                if (Interlocked.CompareExchange(ref _refs, current + 1, current) == current)
                {
                    return true;
                }
            }
        }

        public bool Release()
        {
            var remaining = Interlocked.Decrement(ref _refs);
            return remaining == 0 && Interlocked.CompareExchange(ref _refs, -1, 0) == 0;
        }
    }
}
