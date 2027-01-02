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
    private const nint SqliteTransient = -1;

    private static readonly byte[] JsonTestName = [.. Encoding.UTF8.GetBytes(JsonFilter.FunctionName), 0];
    private static readonly byte[] TallyName = [.. Encoding.UTF8.GetBytes(MatchTally.FunctionName), 0];
    private static readonly byte[] TsJsonName = [.. Encoding.UTF8.GetBytes("ts_json"), 0];
    private static readonly byte[] SelectDictsSql = [.. Encoding.UTF8.GetBytes("SELECT dict_id, bytes FROM _ts_dicts;"), 0];
    private static readonly byte[] SelectDictByIdSql = [.. Encoding.UTF8.GetBytes("SELECT bytes FROM _ts_dicts WHERE dict_id = ?1 LIMIT 1;"), 0];

    private static delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int> _valueType;
    private static delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, long> _valueInt64;
    private static delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, double> _valueDouble;
    private static delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, byte*> _valueBlob;
    private static delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int> _valueBytes;
    private static delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, int, void> _resultInt;
    private static delegate* unmanaged[Cdecl]<nint, byte*, int, nint, void> _resultText;
    private static delegate* unmanaged[Cdecl]<nint, nint, void> _resultValue;
    private static delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, nint> _contextDbHandle;
    private static delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, nint> _stmtDbHandle;
    private static delegate* unmanaged[Cdecl]<nint, byte*, int, nint*, byte**, int> _prepareV2;
    private static delegate* unmanaged[Cdecl]<nint, int> _finalize;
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

    public static void ReturnUtf8(nint context, ReadOnlySpan<byte> utf8)
    {
        if (utf8.IsEmpty)
        {
            byte empty = 0;
            _resultText(context, &empty, 0, SqliteTransient);
            return;
        }

        fixed (byte* ptr = utf8)
        {
            _resultText(context, ptr, utf8.Length, SqliteTransient);
        }
    }

    internal static bool TryLoadDictionariesFromContext(nint context) =>
        _contextDbHandle != null && TryLoadDictionariesFromNativeDb(_contextDbHandle(context));

    internal static bool TryLoadDictionariesFromStmt(nint pStmt) =>
        pStmt != 0 && _stmtDbHandle != null && TryLoadDictionariesFromNativeDb(_stmtDbHandle(pStmt));

    internal static bool TryLoadDictionaryFromContext(nint context, ulong dictId) =>
        _contextDbHandle != null && TryLoadDictionaryFromNativeDb(_contextDbHandle(context), dictId);

    internal static bool TryLoadDictionaryFromStmt(nint pStmt, ulong dictId) =>
        pStmt != 0 && _stmtDbHandle != null && TryLoadDictionaryFromNativeDb(_stmtDbHandle(pStmt), dictId);

    private static bool TryLoadDictionaryFromNativeDb(nint pDb, ulong dictId)
    {
        if (pDb == 0 || dictId == 0 || _prepareV2 == null || _finalize == null)
        {
            return false;
        }

        nint pStmt = 0;
        fixed (byte* sql = SelectDictByIdSql)
        {
            if (_prepareV2(pDb, sql, SelectDictByIdSql.Length - 1, &pStmt, null) != raw.SQLITE_OK || pStmt == 0)
            {
                return false;
            }
        }

        try
        {
            if (NativeSqlite.BindInt64(pStmt, 1, unchecked((long)dictId)) != raw.SQLITE_OK
                || NativeSqlite.Step(pStmt) != raw.SQLITE_ROW)
            {
                return false;
            }

            var bytes = NativeSqlite.ColumnBlobSpan(pStmt, 0);
            if (bytes.IsEmpty)
            {
                return false;
            }

            PayloadCodec.RegisterDictionary(dictId, bytes.ToArray());
            return true;
        }
        finally
        {
            _ = _finalize(pStmt);
        }
    }

    private static bool TryLoadDictionariesFromNativeDb(nint pDb)
    {
        if (pDb == 0 || _prepareV2 == null || _finalize == null)
        {
            return false;
        }

        nint pStmt = 0;
        fixed (byte* sql = SelectDictsSql)
        {
            if (_prepareV2(pDb, sql, SelectDictsSql.Length - 1, &pStmt, null) != raw.SQLITE_OK || pStmt == 0)
            {
                return false;
            }
        }

        var loaded = false;
        try
        {
            while (NativeSqlite.Step(pStmt) == raw.SQLITE_ROW)
            {
                var dictId = unchecked((ulong)NativeSqlite.ColumnInt64(pStmt, 0));
                var bytes = NativeSqlite.ColumnBlobSpan(pStmt, 1);
                if (dictId != 0 && !bytes.IsEmpty)
                {
                    PayloadCodec.RegisterDictionary(dictId, bytes.ToArray());
                    loaded = true;
                }
            }
        }
        finally
        {
            _ = _finalize(pStmt);
        }

        return loaded;
    }

    private static bool Register()
    {
        if (!NativeSqlite.IsAvailable
            || !NativeLibrary.TryGetExport(NativeSqlite.Library, "sqlite3_value_type", out var valueType)
            || !NativeLibrary.TryGetExport(NativeSqlite.Library, "sqlite3_value_int64", out var valueInt64)
            || !NativeLibrary.TryGetExport(NativeSqlite.Library, "sqlite3_value_double", out var valueDouble)
            || !NativeLibrary.TryGetExport(NativeSqlite.Library, "sqlite3_value_blob", out var valueBlob)
            || !NativeLibrary.TryGetExport(NativeSqlite.Library, "sqlite3_value_bytes", out var valueBytes)
            || !NativeLibrary.TryGetExport(NativeSqlite.Library, "sqlite3_result_int", out var resultInt)
            || !NativeLibrary.TryGetExport(NativeSqlite.Library, "sqlite3_result_text", out var resultText)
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
        _resultText = (delegate* unmanaged[Cdecl]<nint, byte*, int, nint, void>)resultText;
        _resultValue = (delegate* unmanaged[Cdecl]<nint, nint, void>)resultValue;
        _createFunction = (delegate* unmanaged[Cdecl]<nint, byte*, int, int, nint, delegate* unmanaged[Cdecl]<nint, int, nint*, void>, nint, nint, nint, int>)createFunction;

        if (NativeLibrary.TryGetExport(NativeSqlite.Library, "sqlite3_context_db_handle", out var contextDb))
        {
            _contextDbHandle = (delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, nint>)contextDb;
        }

        if (NativeLibrary.TryGetExport(NativeSqlite.Library, "sqlite3_db_handle", out var stmtDb))
        {
            _stmtDbHandle = (delegate* unmanaged[Cdecl, SuppressGCTransition]<nint, nint>)stmtDb;
        }

        if (NativeLibrary.TryGetExport(NativeSqlite.Library, "sqlite3_prepare_v2", out var prepareV2)
            && NativeLibrary.TryGetExport(NativeSqlite.Library, "sqlite3_finalize", out var finalize))
        {
            _prepareV2 = (delegate* unmanaged[Cdecl]<nint, byte*, int, nint*, byte**, int>)prepareV2;
            _finalize = (delegate* unmanaged[Cdecl]<nint, int>)finalize;
        }

        var register = (delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<nint, nint, nint, int>, int>)autoExtension;
        return register(&Install) == raw.SQLITE_OK;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Install(nint db, nint error, nint api)
    {
        fixed (byte* jsonTest = JsonTestName)
        fixed (byte* tally = TallyName)
        fixed (byte* tsJson = TsJsonName)
        {
            var created = _createFunction(db, jsonTest, AnyArguments, Utf8 | Deterministic | Innocuous, 0, &JsonFilter.Run, 0, 0, 0);
            if (created != raw.SQLITE_OK)
            {
                return created;
            }

            created = _createFunction(db, tally, 1, Utf8 | Innocuous, 0, &MatchTally.Run, 0, 0, 0);
            if (created != raw.SQLITE_OK)
            {
                return created;
            }

            return _createFunction(db, tsJson, 1, Utf8 | Deterministic | Innocuous, 0, &TsJsonRun, 0, 0, 0);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void TsJsonRun(nint context, int count, nint* arguments)
    {
        if (count != 1)
        {
            return;
        }

        var arg = arguments[0];
        try
        {
            if (_valueType(arg) == raw.SQLITE_BLOB)
            {
                var blob = Bytes(arg);
                if (PayloadCodec.IsEncodedBlob(blob))
                {
                    if (PayloadCodec.TryDecodeToUtf8Span(blob, out var utf8))
                    {
                        ReturnUtf8(context, utf8);
                        return;
                    }

                    if (PayloadCodec.TryReadDictId(blob, out var dictId) && TryLoadDictionaryFromContext(context, dictId) && PayloadCodec.TryDecodeToUtf8Span(blob, out utf8))
                    {
                        ReturnUtf8(context, utf8);
                        return;
                    }
                }
            }
        }
        catch (Exception)
        {
        }

        _resultValue(context, arg);
    }
}
