using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using SQLitePCL;

namespace TerraScale.Engine.Storage;

internal static unsafe class NativeFunctions
{
    private const int Utf8 = 1;
    private const int Deterministic = 0x800;
    private const int Innocuous = 0x200000;
    private const int AnyArguments = -1;

    private static readonly byte[] JsonTestName = [.. Encoding.UTF8.GetBytes(JsonFilter.FunctionName), 0];
    private static readonly byte[] TallyName = [.. Encoding.UTF8.GetBytes(MatchTally.FunctionName), 0];

    private static delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int> _valueType;
    private static delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, long> _valueInt64;
    private static delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, double> _valueDouble;
    private static delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, byte*> _valueBlob;
    private static delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int> _valueBytes;
    private static delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int, void> _resultInt;
    private static delegate* unmanaged[Cdecl]<nint, nint, void> _resultValue;
    private static delegate* unmanaged[Cdecl]<nint, byte*, int, int, nint, delegate* unmanaged[Cdecl]<nint, int, nint*, void>, nint, nint, nint, int> _createFunction;

    public static readonly bool AreRegistered = Register();

    public static int TypeOf(nint value) => _valueType(value);

    public static long Int64(nint value) => _valueInt64(value);

    public static double Double(nint value) => _valueDouble(value);

    public static ReadOnlySpan<byte> Bytes(nint value)
    {
        var start = _valueBlob(value);
        return start is null ? default : new ReadOnlySpan<byte>(start, _valueBytes(value));
    }

    public static void Return(nint context, int result) => _resultInt(context, result);

    public static void ReturnValue(nint context, nint value) => _resultValue(context, value);

    private static bool Register()
    {
        if (!NativeSqlite.IsAvailable
            || !NativeLibrary.TryGetExport(NativeSqlite.Library, "sqlite3_value_type", out var valueType)
            || !NativeLibrary.TryGetExport(NativeSqlite.Library, "sqlite3_value_int64", out var valueInt64)
            || !NativeLibrary.TryGetExport(NativeSqlite.Library, "sqlite3_value_double", out var valueDouble)
            || !NativeLibrary.TryGetExport(NativeSqlite.Library, "sqlite3_value_blob", out var valueBlob)
            || !NativeLibrary.TryGetExport(NativeSqlite.Library, "sqlite3_value_bytes", out var valueBytes)
            || !NativeLibrary.TryGetExport(NativeSqlite.Library, "sqlite3_result_int", out var resultInt)
            || !NativeLibrary.TryGetExport(NativeSqlite.Library, "sqlite3_result_value", out var resultValue)
            || !NativeLibrary.TryGetExport(NativeSqlite.Library, "sqlite3_create_function_v2", out var createFunction)
            || !NativeLibrary.TryGetExport(NativeSqlite.Library, "sqlite3_auto_extension", out var autoExtension))
        {
            return false;
        }

        _valueType = (delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int>)valueType;
        _valueInt64 = (delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, long>)valueInt64;
        _valueDouble = (delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, double>)valueDouble;
        _valueBlob = (delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, byte*>)valueBlob;
        _valueBytes = (delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int>)valueBytes;
        _resultInt = (delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int, void>)resultInt;
        _resultValue = (delegate* unmanaged[Cdecl]<nint, nint, void>)resultValue;
        _createFunction = (delegate* unmanaged[Cdecl]<nint, byte*, int, int, nint, delegate* unmanaged[Cdecl]<nint, int, nint*, void>, nint, nint, nint, int>)createFunction;
        var register = (delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<nint, nint, nint, int>, int>)autoExtension;
        return register(&Install) == raw.SQLITE_OK;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Install(nint db, nint error, nint api)
    {
        fixed (byte* jsonTest = JsonTestName)
        fixed (byte* tally = TallyName)
        {
            var created = _createFunction(db, jsonTest, AnyArguments, Utf8 | Deterministic | Innocuous, 0, &JsonFilter.Run, 0, 0, 0);
            return created != raw.SQLITE_OK
                ? created
                : _createFunction(db, tally, 1, Utf8 | Innocuous, 0, &MatchTally.Run, 0, 0, 0);
        }
    }
}
