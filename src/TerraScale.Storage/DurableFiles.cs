using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TerraScale.Storage;

internal static partial class DurableFiles
{
    private const int LinuxReadOnlyCloseOnExec = 0x80000;
    private const int MaxCachedDirectoryStates = 4096;
    private const uint SyncFileRangeWaitBefore = 1u;
    private const uint SyncFileRangeWrite = 2u;
    private const uint SyncFileRangeWaitAfter = 4u;
    private const uint SyncFileRangeWriteAndWait = SyncFileRangeWaitBefore | SyncFileRangeWrite | SyncFileRangeWaitAfter;
    private const int PosixFadvDontNeed = 4;
    private const long WritebackPageSize = 4096L;
    private const long WritebackChunkBytes = 4L * 1024 * 1024;
    private const long PacedFlushThresholdBytes = 8L * 1024 * 1024;
    private static readonly TimeSpan WritebackPollDelay = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan WritebackWindowPause = TimeSpan.FromMilliseconds(25);
    private static readonly TimeSpan PacedFlushPause = TimeSpan.FromMilliseconds(15);

    private static readonly ConcurrentDictionary<string, DirectorySyncState> DirectoryStates = new(StringComparer.Ordinal);
    private static int _pruning;

    public static void CreateDirectory(string directory)
    {
        if (Directory.Exists(directory))
        {
            return;
        }

        var created = new List<string>();
        var current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        while (!Directory.Exists(current))
        {
            created.Add(current);
            current = Path.GetDirectoryName(current) ?? throw new IOException($"Directory '{directory}' has no existing ancestor.");
        }

        Directory.CreateDirectory(directory);
        SyncDirectory(current);
        for (var i = created.Count - 1; i > 0; i--)
        {
            SyncDirectory(created[i]);
        }
    }

    public static void Commit(string stagingPath, string finalPath)
    {
        File.Move(stagingPath, finalPath, overwrite: true);
        SyncDirectory(Path.GetDirectoryName(finalPath) ?? throw new IOException($"Path '{finalPath}' has no parent directory."));
    }

    public static void SyncDirectory(string directory)
    {
        int flags;
        if (OperatingSystem.IsLinux())
        {
            flags = LinuxReadOnlyCloseOnExec;
        }
        else if (OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD())
        {
            flags = 0;
        }
        else
        {
            return;
        }

        var key = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var state = DirectoryStates.GetOrAdd(key, static _ => new DirectorySyncState());
        state.Sync(key, flags);

        if (DirectoryStates.Count > MaxCachedDirectoryStates)
        {
            PruneIdleStates();
        }
    }

    public static IAsyncDisposable StartWritebackPacer(
        string path,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsLinux())
        {
            return NoOpAsyncDisposable.Instance;
        }

        return new WritebackPacer(path, timeProvider, cancellationToken);
    }

    public static async ValueTask FlushFilePacedAsync(
        string path,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        if (OperatingSystem.IsLinux())
        {
            var length = RandomAccess.GetLength(handle);
            if (length >= PacedFlushThresholdBytes)
            {
                for (long offset = 0; offset < length; offset += WritebackChunkBytes)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var remaining = length - offset;
                    var chunk = remaining < WritebackChunkBytes ? remaining : WritebackChunkBytes;
                    FlushRange(handle, offset, chunk, SyncFileRangeWriteAndWait, evict: true);
                    if (offset + chunk < length)
                    {
                        await Task.Delay(PacedFlushPause, timeProvider, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
        }

        RandomAccess.FlushToDisk(handle);
    }

    private static void FlushRange(SafeFileHandle handle, long offset, long length, uint flags, bool evict)
    {
        if (handle.IsClosed || handle.IsInvalid)
        {
            return;
        }

        var added = false;
        try
        {
            handle.DangerousAddRef(ref added);
            var fd = (int)handle.DangerousGetHandle();
            _ = SyncFileRange(fd, offset, length, flags);
            if (evict)
            {
                _ = PosixFadvise(fd, offset, length, PosixFadvDontNeed);
            }
        }
        finally
        {
            if (added)
            {
                handle.DangerousRelease();
            }
        }
    }

    private static void PruneIdleStates()
    {
        if (Interlocked.CompareExchange(ref _pruning, 1, 0) != 0)
        {
            return;
        }

        try
        {
            foreach (var entry in DirectoryStates)
            {
                if (entry.Value.IsIdle)
                {
                    DirectoryStates.TryRemove(entry);
                }
            }
        }
        finally
        {
            Volatile.Write(ref _pruning, 0);
        }
    }

    private static void FsyncDirectory(string directory, int flags)
    {
        var fd = Open(directory, flags);
        if (fd < 0)
        {
            throw new IOException($"Cannot open directory '{directory}' to sync it (errno {Marshal.GetLastPInvokeError().ToString(CultureInfo.InvariantCulture)}).");
        }

        try
        {
            if (Fsync(fd) != 0)
            {
                throw new IOException($"Cannot sync directory '{directory}' (errno {Marshal.GetLastPInvokeError().ToString(CultureInfo.InvariantCulture)}).");
            }
        }
        finally
        {
            _ = Close(fd);
        }
    }

    [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Open(string path, int flags);

    [LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static partial int Fsync(int fd);

    [LibraryImport("libc", EntryPoint = "close")]
    private static partial int Close(int fd);

    [LibraryImport("libc", EntryPoint = "sync_file_range", SetLastError = true)]
    private static partial int SyncFileRange(int fd, long offset, long nbytes, uint flags);

    [LibraryImport("libc", EntryPoint = "posix_fadvise", SetLastError = true)]
    private static partial int PosixFadvise(int fd, long offset, long len, int advice);

    private sealed class NoOpAsyncDisposable : IAsyncDisposable
    {
        public static readonly NoOpAsyncDisposable Instance = new();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class WritebackPacer : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cts;
        private readonly Task _loop;
        private SafeFileHandle? _handle;
        private int _disposed;

        public WritebackPacer(string path, TimeProvider timeProvider, CancellationToken cancellationToken)
        {
            _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _loop = Task.Run(() => RunAsync(path, timeProvider, _cts.Token), CancellationToken.None);
        }

        private async Task RunAsync(string path, TimeProvider timeProvider, CancellationToken ct)
        {
            try
            {
                SafeFileHandle? handle = null;
                while (handle is null)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    }
                    catch (FileNotFoundException)
                    {
                        await Task.Delay(WritebackPollDelay, timeProvider, ct).ConfigureAwait(false);
                    }
                    catch (DirectoryNotFoundException)
                    {
                        await Task.Delay(WritebackPollDelay, timeProvider, ct).ConfigureAwait(false);
                    }
                }

                _handle = handle;
                long completed = 0;
                long submitted = 0;
                while (!ct.IsCancellationRequested)
                {
                    var length = RandomAccess.GetLength(handle);
                    var flushable = (length / WritebackPageSize) * WritebackPageSize;
                    while (flushable - submitted >= WritebackChunkBytes)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (submitted > completed)
                        {
                            FlushRange(handle, completed, submitted - completed, SyncFileRangeWriteAndWait, evict: true);
                            completed = submitted;
                            await Task.Delay(WritebackWindowPause, timeProvider, ct).ConfigureAwait(false);
                        }

                        FlushRange(handle, submitted, WritebackChunkBytes, SyncFileRangeWrite, evict: false);
                        submitted += WritebackChunkBytes;
                    }

                    await Task.Delay(WritebackPollDelay, timeProvider, ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                await _cts.CancelAsync().ConfigureAwait(false);
                await _loop.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
            }
            finally
            {
                _handle?.Dispose();
                _cts.Dispose();
            }
        }
    }

    private sealed class DirectorySyncState
    {
        private readonly object _monitor = new();
        private long _startedEpoch;
        private long _finishedEpoch;
        private long _lastSuccessEpoch;
        private Exception? _lastError;
        private bool _syncing;
        private int _active;

        public bool IsIdle => Volatile.Read(ref _active) == 0;

        public void Sync(string directory, int flags)
        {
            Interlocked.Increment(ref _active);
            try
            {
                long myEpoch;
                var isLeader = false;
                lock (_monitor)
                {
                    if (!_syncing)
                    {
                        _syncing = true;
                        myEpoch = ++_startedEpoch;
                        isLeader = true;
                    }
                    else
                    {
                        var neededEpoch = _startedEpoch + 1;
                        myEpoch = neededEpoch;
                        while (_finishedEpoch < neededEpoch)
                        {
                            if (!_syncing)
                            {
                                _syncing = true;
                                myEpoch = ++_startedEpoch;
                                isLeader = true;
                                break;
                            }

                            Monitor.Wait(_monitor);
                        }

                        if (!isLeader)
                        {
                            if (_lastSuccessEpoch >= neededEpoch)
                            {
                                return;
                            }

                            throw new IOException(_lastError?.Message ?? $"Cannot sync directory '{directory}'.", _lastError);
                        }
                    }
                }

                Exception? failure = null;
                try
                {
                    FsyncDirectory(directory, flags);
                }
                catch (Exception ex)
                {
                    failure = ex;
                    throw;
                }
                finally
                {
                    lock (_monitor)
                    {
                        _finishedEpoch = myEpoch;
                        if (failure is null)
                        {
                            _lastSuccessEpoch = myEpoch;
                            _lastError = null;
                        }
                        else
                        {
                            _lastError = failure;
                        }

                        _syncing = false;
                        Monitor.PulseAll(_monitor);
                    }
                }
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }
    }
}
