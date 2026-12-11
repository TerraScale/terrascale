using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;

namespace TerraScale.Storage;

internal static partial class DurableFiles
{
    private const int LinuxReadOnlyCloseOnExec = 0x80000;
    private const int MaxCachedDirectoryStates = 4096;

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
