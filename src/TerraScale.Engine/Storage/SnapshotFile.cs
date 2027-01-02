using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace TerraScale.Engine.Storage;

internal readonly record struct SnapshotPageEntry(SnapshotNavigation? Navigation, byte[]? Data)
{
    internal int EstimatedBytes => 1024 + (Navigation?.Length ?? Data?.Length ?? SnapshotNavigation.PageBytes);
}

internal sealed unsafe class SnapshotFile(long length, SnapshotNavigation? navigation, BoundedLruCache<SnapshotPageEntry> pages, string? pageKey)
{
    private const int PageBytes = SnapshotNavigation.PageBytes;
    private const string Name = "ts_immutable";
    private static readonly Methods* Io = CreateMethods();
    internal static readonly bool Available = Register();
    [ThreadStatic] private static SnapshotFile? _opening;

    private readonly List<SnapshotSegment> _segments = [];
    private bool _dictionariesLoaded;
    internal long? Missing { get; private set; }

    internal bool TryAdd(long requested, SnapshotSegment segment)
    {
        if (segment.Offset < 0 || segment.Offset > length - segment.Data.Length
            || requested < segment.Offset || requested >= segment.Offset + segment.Data.Length)
        {
            return false;
        }

        foreach (var existing in _segments)
        {
            if (existing.Offset < segment.Offset + segment.Data.Length && segment.Offset < existing.Offset + existing.Data.Length)
            {
                return false;
            }
        }

        _segments.Add(segment);
        if (pageKey is not null && requested % PageBytes == 0 && requested - segment.Offset <= segment.Data.Length - PageBytes)
        {
            var page = segment.Data.Slice((int)(requested - segment.Offset), PageBytes).ToArray();
            pages.Set($"{pageKey}:{requested}", new SnapshotPageEntry(null, page));
        }

        return true;
    }

    internal void Open(SqliteConnection connection)
    {
        Missing = null;
        _opening = this;
        try
        {
            connection.Open();
            if (!_dictionariesLoaded && connection.Handle is { } db)
            {
                PayloadCodec.LoadDictionariesRaw(db);
                if (Missing is null)
                {
                    _dictionariesLoaded = true;
                }
            }
        }
        finally
        {
            _opening = null;
        }
    }

    private static readonly string ConnectionString = new SqliteConnectionStringBuilder
    {
        DataSource = $"file:ts_snapshot?immutable=1&vfs={Name}",
        Mode = SqliteOpenMode.ReadOnly,
        Cache = SqliteCacheMode.Private,
        Pooling = false,
    }.ToString();

    internal static SqliteConnection CreateConnection() => new(ConnectionString);

    private int Copy(long offset, Span<byte> target)
    {
        if (offset < 0 || offset > length - target.Length)
        {
            target.Clear();
            return raw.SQLITE_IOERR_SHORT_READ;
        }

        while (!target.IsEmpty)
        {
            var count = 0;
            foreach (var segment in _segments)
            {
                var index = offset - segment.Offset;
                if (index >= 0 && index < segment.Data.Length)
                {
                    count = Math.Min(target.Length, segment.Data.Length - (int)index);
                    segment.Data.Span.Slice((int)index, count).CopyTo(target);
                    break;
                }
            }

            if (count == 0 && navigation is not null)
            {
                count = navigation.Copy(offset, target);
            }

            if (count == 0 && pageKey is not null && offset % PageBytes == 0
                && pages.TryGet($"{pageKey}:{offset}", out var entry) && entry.Data is { } page)
            {
                count = Math.Min(target.Length, page.Length);
                page.AsSpan(0, count).CopyTo(target);
            }

            if (count == 0)
            {
                Missing ??= offset;
                return raw.SQLITE_IOERR_READ;
            }

            offset += count;
            target = target[count..];
        }

        return raw.SQLITE_OK;
    }

    private long Length => length;

    [StructLayout(LayoutKind.Sequential)]
    private struct Vfs
    {
        public int Version, FileBytes, MaxPath;
        public nint Next, Name, Context;
        public delegate* unmanaged[Cdecl]<Vfs*, byte*, FileHandle*, int, int*, int> Open;
        public nint Delete, Access, FullPathname, DlOpen, DlError, DlSym, DlClose, Randomness, Sleep, CurrentTime, GetLastError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileHandle
    {
        public Methods* Methods;
        public nint Handle;
        public readonly SnapshotFile Source => (SnapshotFile)GCHandle.FromIntPtr(Handle).Target!;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Methods
    {
        public int Version;
        public delegate* unmanaged[Cdecl]<FileHandle*, int> Close;
        public delegate* unmanaged[Cdecl]<FileHandle*, byte*, int, long, int> Read, Write;
        public delegate* unmanaged[Cdecl]<FileHandle*, long, int> Truncate;
        public delegate* unmanaged[Cdecl]<FileHandle*, int, int> Sync;
        public delegate* unmanaged[Cdecl]<FileHandle*, long*, int> Size;
        public delegate* unmanaged[Cdecl]<FileHandle*, int, int> Lock, Unlock;
        public delegate* unmanaged[Cdecl]<FileHandle*, int*, int> Reserved;
        public delegate* unmanaged[Cdecl]<FileHandle*, int, void*, int> Control;
        public delegate* unmanaged[Cdecl]<FileHandle*, int> SectorSize, Characteristics;
    }

    private static bool Register()
    {
        var lib = NativeSqlite.Library;
        if (lib == 0 || !NativeLibrary.TryGetExport(lib, "sqlite3_vfs_find", out var find)
            || !NativeLibrary.TryGetExport(lib, "sqlite3_vfs_register", out var register))
        {
            return false;
        }

        var original = ((delegate* unmanaged[Cdecl]<byte*, Vfs*>)find)(null);
        if (original == null)
        {
            return false;
        }

        var vfs = (Vfs*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(SnapshotFile), sizeof(Vfs));
        *vfs = *original;
        vfs->Version = 1;
        vfs->FileBytes = sizeof(FileHandle);
        vfs->Next = 0;
        vfs->Name = Marshal.StringToCoTaskMemUTF8(Name);
        vfs->Open = &OpenFile;
        return ((delegate* unmanaged[Cdecl]<Vfs*, int, int>)register)(vfs, 0) == raw.SQLITE_OK;
    }

    private static Methods* CreateMethods()
    {
        var methods = (Methods*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(SnapshotFile), sizeof(Methods));
        *methods = new Methods
        {
            Version = 1, Close = &Close, Read = &Read, Write = &Write, Truncate = &Truncate, Sync = &NoOp,
            Size = &Size, Lock = &NoOp, Unlock = &NoOp, Reserved = &Reserved, Control = &Control,
            SectorSize = &SectorSize, Characteristics = &Characteristics,
        };
        return methods;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OpenFile(Vfs* vfs, byte* path, FileHandle* file, int flags, int* actual)
    {
        file->Methods = null;
        if (_opening is not { } source || (flags & raw.SQLITE_OPEN_MAIN_DB) == 0 || (flags & raw.SQLITE_OPEN_READONLY) == 0)
        {
            return raw.SQLITE_CANTOPEN;
        }

        file->Handle = GCHandle.ToIntPtr(GCHandle.Alloc(source));
        file->Methods = Io;
        if (actual != null)
        {
            *actual = raw.SQLITE_OPEN_READONLY;
        }

        return raw.SQLITE_OK;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Close(FileHandle* file)
    {
        GCHandle.FromIntPtr(file->Handle).Free();
        file->Methods = null;
        return raw.SQLITE_OK;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Read(FileHandle* file, byte* buffer, int count, long offset) =>
        count < 0 ? raw.SQLITE_IOERR_READ : file->Source.Copy(offset, new Span<byte>(buffer, count));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Size(FileHandle* file, long* size)
    {
        *size = file->Source.Length;
        return raw.SQLITE_OK;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Reserved(FileHandle* file, int* value)
    {
        *value = 0;
        return raw.SQLITE_OK;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Write(FileHandle* file, byte* buffer, int count, long offset) => raw.SQLITE_READONLY;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Truncate(FileHandle* file, long size) => raw.SQLITE_READONLY;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NoOp(FileHandle* file, int flags) => raw.SQLITE_OK;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Control(FileHandle* file, int op, void* argument) => raw.SQLITE_NOTFOUND;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SectorSize(FileHandle* file) => 4096;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Characteristics(FileHandle* file) => 0x2000;
}
