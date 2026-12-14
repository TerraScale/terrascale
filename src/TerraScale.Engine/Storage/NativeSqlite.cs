using System.Buffers;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Unicode;
using SQLitePCL;

namespace TerraScale.Engine.Storage;

internal static unsafe class NativeSqlite
{
    private const int StackAllocMaxChars = 85;
    private const int StackAllocBytes = 256;
    private const nint SqliteStatic = 0;
    private const nint SqliteTransient = -1;

    private static readonly delegate* unmanaged[Cdecl]<nint, int> _step;
    private static readonly delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int> _stepFast;
    private static readonly delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int> _reset;
    private static readonly delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int> _clearBindings;
    private static readonly delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int, int> _colType;
    private static readonly delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int, long> _colInt64;
    private static readonly delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int, double> _colDouble;
    private static readonly delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int, byte*> _colBlob;
    private static readonly delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int, byte*> _colText;
    private static readonly delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int, int> _colBytes;
    private static readonly delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int, int> _bindNull;
    private static readonly delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int, long, int> _bindInt64;
    private static readonly delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int, double, int> _bindDouble;
    private static readonly delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int, byte*, int, nint, int> _bindText;
    private static readonly delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int, byte*, int, nint, int> _bindBlob;
    private static readonly delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, long> _lastInsertRowid;
    private static readonly delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int> _getAutocommit;

    public static readonly bool IsAvailable;
    internal static readonly nint Library;

    static NativeSqlite()
    {
        try
        {
            _ = raw.sqlite3_libversion();
        }
        catch
        {
        }

        var loaded =
            NativeLibrary.TryLoad("e_sqlite3", typeof(SQLite3Provider_e_sqlite3).Assembly, null, out var lib)
            || NativeLibrary.TryLoad("e_sqlite3", typeof(raw).Assembly, null, out lib)
            || NativeLibrary.TryLoad("e_sqlite3", typeof(NativeSqlite).Assembly, null, out lib)
            || NativeLibrary.TryLoad("libe_sqlite3.so", out lib);

        if (!loaded)
        {
            IsAvailable = false;
            return;
        }

        Library = lib;
        if (NativeLibrary.TryGetExport(lib, "sqlite3_step", out var pStep)
            && NativeLibrary.TryGetExport(lib, "sqlite3_reset", out var pReset)
            && NativeLibrary.TryGetExport(lib, "sqlite3_clear_bindings", out var pClearBindings)
            && NativeLibrary.TryGetExport(lib, "sqlite3_column_type", out var pColType)
            && NativeLibrary.TryGetExport(lib, "sqlite3_column_int64", out var pColInt64)
            && NativeLibrary.TryGetExport(lib, "sqlite3_column_double", out var pColDouble)
            && NativeLibrary.TryGetExport(lib, "sqlite3_column_blob", out var pColBlob)
            && NativeLibrary.TryGetExport(lib, "sqlite3_column_text", out var pColText)
            && NativeLibrary.TryGetExport(lib, "sqlite3_column_bytes", out var pColBytes)
            && NativeLibrary.TryGetExport(lib, "sqlite3_bind_null", out var pBindNull)
            && NativeLibrary.TryGetExport(lib, "sqlite3_bind_int64", out var pBindInt64)
            && NativeLibrary.TryGetExport(lib, "sqlite3_bind_double", out var pBindDouble)
            && NativeLibrary.TryGetExport(lib, "sqlite3_bind_text", out var pBindText)
            && NativeLibrary.TryGetExport(lib, "sqlite3_bind_blob", out var pBindBlob)
            && NativeLibrary.TryGetExport(lib, "sqlite3_last_insert_rowid", out var pLastInsertRowid)
            && NativeLibrary.TryGetExport(lib, "sqlite3_get_autocommit", out var pGetAutocommit))
        {
            _step = (delegate* unmanaged[Cdecl]<nint, int>)pStep;
            _stepFast = (delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int>)pStep;
            _reset = (delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int>)pReset;
            _clearBindings = (delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int>)pClearBindings;
            _colType = (delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int, int>)pColType;
            _colInt64 = (delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int, long>)pColInt64;
            _colDouble = (delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int, double>)pColDouble;
            _colBlob = (delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int, byte*>)pColBlob;
            _colText = (delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int, byte*>)pColText;
            _colBytes = (delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int, int>)pColBytes;
            _bindNull = (delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int, int>)pBindNull;
            _bindInt64 = (delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int, long, int>)pBindInt64;
            _bindDouble = (delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int, double, int>)pBindDouble;
            _bindText = (delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int, byte*, int, nint, int>)pBindText;
            _bindBlob = (delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int, byte*, int, nint, int>)pBindBlob;
            _lastInsertRowid = (delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, long>)pLastInsertRowid;
            _getAutocommit = (delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int>)pGetAutocommit;
            IsAvailable = true;
            return;
        }

        NativeLibrary.Free(lib);
        IsAvailable = false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Step(nint pStmt) => _step(pStmt);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int StepFast(nint pStmt) => _stepFast(pStmt);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Reset(nint pStmt) => _reset(pStmt);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int ClearBindings(nint pStmt) => _clearBindings(pStmt);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int ColumnType(nint pStmt, int col) => _colType(pStmt, col);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long ColumnInt64(nint pStmt, int col) => _colInt64(pStmt, col);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double ColumnDouble(nint pStmt, int col) => _colDouble(pStmt, col);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ReadOnlySpan<byte> ColumnBlobSpan(nint pStmt, int col)
    {
        var p = _colBlob(pStmt, col);
        if (p == null)
        {
            return ReadOnlySpan<byte>.Empty;
        }

        var len = _colBytes(pStmt, col);
        return len <= 0 ? ReadOnlySpan<byte>.Empty : new ReadOnlySpan<byte>(p, len);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ReadOnlySpan<byte> ColumnTextSpan(nint pStmt, int col)
    {
        var p = _colText(pStmt, col);
        if (p == null)
        {
            return ReadOnlySpan<byte>.Empty;
        }

        var len = _colBytes(pStmt, col);
        return len <= 0 ? ReadOnlySpan<byte>.Empty : new ReadOnlySpan<byte>(p, len);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int BindNull(nint pStmt, int idx) => _bindNull(pStmt, idx);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int BindInt64(nint pStmt, int idx, long value) => _bindInt64(pStmt, idx, value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int BindDouble(nint pStmt, int idx, double value) => _bindDouble(pStmt, idx, value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int BindText(nint pStmt, int idx, string value) =>
        BindText(pStmt, idx, value.AsSpan());

    public static int BindText(nint pStmt, int idx, ReadOnlySpan<char> value)
    {
        if (value.IsEmpty)
        {
            byte dummy = 0;
            return _bindText(pStmt, idx, &dummy, 0, SqliteTransient);
        }

        if (value.Length <= StackAllocMaxChars)
        {
            Span<byte> buf = stackalloc byte[StackAllocBytes];
            _ = Utf8.FromUtf16(value, buf, out _, out var written);
            fixed (byte* p = buf)
            {
                return _bindText(pStmt, idx, p, written, SqliteTransient);
            }
        }

        return BindTextPooled(pStmt, idx, value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int BindUtf8(nint pStmt, int idx, ReadOnlySpan<byte> utf8)
    {
        if (utf8.IsEmpty)
        {
            byte dummy = 0;
            return _bindText(pStmt, idx, &dummy, 0, SqliteTransient);
        }

        fixed (byte* p = utf8)
        {
            return _bindText(pStmt, idx, p, utf8.Length, SqliteTransient);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int BindUtf8Static(nint pStmt, int idx, ReadOnlySpan<byte> utf8)
    {
        if (utf8.IsEmpty)
        {
            return _bindText(pStmt, idx, (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetReference("\0"u8)), 0, SqliteStatic);
        }

        fixed (byte* p = utf8)
        {
            return _bindText(pStmt, idx, p, utf8.Length, SqliteStatic);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int BindBlob(nint pStmt, int idx, ReadOnlySpan<byte> blob)
    {
        if (blob.IsEmpty)
        {
            byte dummy = 0;
            return _bindBlob(pStmt, idx, &dummy, 0, SqliteTransient);
        }

        fixed (byte* p = blob)
        {
            return _bindBlob(pStmt, idx, p, blob.Length, SqliteTransient);
        }
    }

    public static void BindValue(nint pStmt, int idx, object? value)
    {
        switch (value)
        {
            case null:
            case DBNull:
                _ = BindNull(pStmt, idx);
                break;
            case string s:
                _ = BindText(pStmt, idx, s);
                break;
            case long l:
                _ = BindInt64(pStmt, idx, l);
                break;
            case int i:
                _ = BindInt64(pStmt, idx, i);
                break;
            case double d:
                _ = BindDouble(pStmt, idx, d);
                break;
            case bool b:
                _ = BindInt64(pStmt, idx, b ? 1L : 0L);
                break;
            case byte[] bytes:
                _ = BindBlob(pStmt, idx, bytes);
                break;
            default:
                _ = BindText(pStmt, idx, Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty);
                break;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long LastInsertRowid(nint pDb) => _lastInsertRowid(pDb);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int GetAutocommit(nint pDb) => _getAutocommit(pDb);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int BindTextPooled(nint pStmt, int idx, ReadOnlySpan<char> value)
    {
        var maxBytes = Encoding.UTF8.GetMaxByteCount(value.Length);
        var rented = ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
            _ = Utf8.FromUtf16(value, rented, out _, out var len);
            fixed (byte* p = rented)
            {
                return _bindText(pStmt, idx, p, len, SqliteTransient);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }
}
