using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using SQLitePCL;
using TerraScale.Engine.Schema;

namespace TerraScale.Engine.Storage;

internal static partial class DocumentCodec
{
    private static readonly SearchValues<byte> JsonWhitespace = SearchValues.Create(" \t\r\n"u8);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ReadOnlySpan<byte> DecodeColJson(sqlite3_stmt? stmt, nint pStmt, int col, out byte[]? owner)
    {
        var span = pStmt != 0 ? NativeSqlite.ColumnBlobSpan(pStmt, col) : raw.sqlite3_column_blob(stmt!, col);
        if (span.Length < 8 || (span[0] != 1 && span[0] != 2 && span[0] != (byte)'T'))
        {
            owner = null;
            return span;
        }

        return DecodeColJsonSlow(stmt, pStmt, col, span, out owner);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ReadOnlySpan<byte> DecodeColJsonSlow(sqlite3_stmt? stmt, nint pStmt, int col, ReadOnlySpan<byte> span, out byte[]? owner)
    {
        var type = pStmt != 0 ? NativeSqlite.ColumnType(pStmt, col) : raw.sqlite3_column_type(stmt!, col);
        if (type == raw.SQLITE_BLOB && PayloadCodec.IsEncodedBlob(span))
        {
            if (PayloadCodec.TryDecodeToUtf8(span, out var decoded))
            {
                owner = decoded;
                return decoded;
            }

            if (PayloadCodec.TryReadDictId(span, out var dictId) && TryReloadDictForStmt(stmt, pStmt, dictId) && PayloadCodec.TryDecodeToUtf8(span, out decoded))
            {
                owner = decoded;
                return decoded;
            }
        }

        owner = null;
        return span;
    }

    private static bool TryReloadDictForStmt(sqlite3_stmt? stmt, nint pStmt, ulong dictId)
    {
        if (pStmt != 0 && NativeFunctions.TryLoadDictionaryFromStmt(pStmt, dictId))
        {
            return true;
        }

        if (stmt is not null)
        {
            var db = raw.sqlite3_db_handle(stmt);
            if (db is not null)
            {
                return PayloadCodec.TryLoadDictionaryRaw(db, dictId);
            }
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ReadOnlySpan<byte> DecodeSpanIfEncoded(ReadOnlySpan<byte> span, out byte[]? owner) =>
        DecodeSpanIfEncoded(span, null, out owner);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ReadOnlySpan<byte> DecodeSpanIfEncoded(ReadOnlySpan<byte> span, sqlite3? db, out byte[]? owner)
    {
        if (span.Length >= 8
            && (span[0] == 1 || span[0] == 2 || span[0] == (byte)'T')
            && PayloadCodec.IsEncodedBlob(span))
        {
            if (PayloadCodec.TryDecodeToUtf8(span, out var decoded))
            {
                owner = decoded;
                return decoded;
            }

            if (db is not null
                && PayloadCodec.TryReadDictId(span, out var dictId)
                && PayloadCodec.TryLoadDictionaryRaw(db, dictId)
                && PayloadCodec.TryDecodeToUtf8(span, out decoded))
            {
                owner = decoded;
                return decoded;
            }
        }

        owner = null;
        return span;
    }

    internal static string MinifyJsonUtf8ToString(ReadOnlySpan<byte> json)
    {
        if (json.IndexOfAny(JsonWhitespace) < 0)
        {
            return Encoding.UTF8.GetString(json);
        }

        var rented = ArrayPool<byte>.Shared.Rent(json.Length);
        try
        {
            var written = MinifyJsonUtf8(json, rented);
            return Encoding.UTF8.GetString(rented, 0, written);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    internal static int MinifyJsonUtf8(ReadOnlySpan<byte> json, Span<byte> dest)
    {
        var pos = 0;
        var inString = false;
        for (var i = 0; i < json.Length; i++)
        {
            var b = json[i];
            if (inString)
            {
                dest[pos++] = b;
                if (b == (byte)'\\' && i + 1 < json.Length)
                {
                    dest[pos++] = json[++i];
                }
                else if (b == (byte)'"')
                {
                    inString = false;
                }

                continue;
            }

            if (b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            {
                continue;
            }

            if (b == (byte)'"')
            {
                inString = true;
            }

            dest[pos++] = b;
        }

        return pos;
    }

    private static JsonElement ParseOrStringUtf8(ReadOnlySpan<byte> utf8)
    {
        try
        {
            return EngineJson.NormalizeDetached(EngineJson.ParseStandalone(utf8));
        }
        catch (JsonException)
        {
            return EngineJson.ToElement(Encoding.UTF8.GetString(utf8));
        }
    }

    private static void AppendSearchJsonStringUtf8(ArrayBufferWriter<byte> buf, string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        try
        {
            Span<bool> containerIsArray = stackalloc bool[64];
            var depth = 0;
            var reader = new Utf8JsonReader(bytes);
            while (reader.Read())
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.StartArray:
                        if (depth < containerIsArray.Length) { containerIsArray[depth] = true; }
                        depth++;
                        break;
                    case JsonTokenType.StartObject:
                        if (depth < containerIsArray.Length) { containerIsArray[depth] = false; }
                        depth++;
                        break;
                    case JsonTokenType.EndArray:
                    case JsonTokenType.EndObject:
                        if (depth > 0) { depth--; }
                        break;
                    case JsonTokenType.String:
                        if (!reader.ValueIsEscaped) { AppendSearchTokenUtf8(buf, reader.ValueSpan); }
                        else { AppendSearchTokenString(buf, reader.GetString()); }
                        break;
                    case JsonTokenType.Number:
                        if (depth == 0 || (depth <= containerIsArray.Length && !containerIsArray[depth - 1]))
                        {
                            AppendSearchTokenUtf8(buf, reader.ValueSpan);
                        }
                        break;
                    case JsonTokenType.True:
                        AppendSearchTokenUtf8(buf, "true"u8);
                        break;
                    case JsonTokenType.False:
                        AppendSearchTokenUtf8(buf, "false"u8);
                        break;
                }
            }
        }
        catch (JsonException)
        {
            AppendSearchTokenUtf8(buf, bytes);
        }
    }

    private static bool HasDeclaredSearchableFields(CollectionDefinition schema)
    {
        for (var i = 0; i < schema.Fields.Count; i++)
        {
            if (schema.Fields[i].Searchable) { return true; }
        }
        return false;
    }
}
