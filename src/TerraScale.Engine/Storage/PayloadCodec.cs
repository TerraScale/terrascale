using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using ZstdSharp;
using ZstdSharp.Unsafe;

namespace TerraScale.Engine.Storage;

public static partial class PayloadCodec
{
    public const int StandaloneHeaderBytes = 8;
    public const int DictHeaderBytes = 12;
    public const int DefaultCompressionLevel = 6;
    public const int DefaultPlainCompressionLevel = 5;
    public const int DefaultVectorCompressionLevel = 3;
    public const int DefaultDictionaryBytes = 32 * 1024;
    public const int MinStandaloneCompressBytes = 64;
    public const int MinDictCompressBytes = 24;
    private const int MinDictionaryBytes = 256;
    private const int MinDictionaryTotalSampleBytes = 512;
    private const int MaxRegisteredDictionaries = 16 * 1024;
    private const long MaxRegisteredDictionaryBytes = 64L * 1024 * 1024;
    private const int EvictionTargetDictionaries = MaxRegisteredDictionaries * 9 / 10;
    private const long EvictionTargetDictionaryBytes = MaxRegisteredDictionaryBytes * 9 / 10;
    internal const int MaxDecompressedBytes = 32 * 1024 * 1024;

    private static ReadOnlySpan<byte> StandaloneMagic => "TSZ1"u8;
    private const byte TagZstdDict = 0x02;

    public const string DictsTableName = "_ts_dicts";

    public const string CreateDictsTableSql = """
        CREATE TABLE IF NOT EXISTS _ts_dicts (
            dict_id INTEGER PRIMARY KEY,
            collection TEXT NOT NULL,
            bytes BLOB NOT NULL
        ) WITHOUT ROWID;
        """;

    public const string UpsertDictSql =
        "INSERT OR IGNORE INTO _ts_dicts (dict_id, collection, bytes) VALUES (@dictId, @collection, @bytes);";

    public const string SelectAllDictsSql =
        "SELECT dict_id, collection, bytes FROM _ts_dicts;";

    public const string SelectDictByIdSql =
        "SELECT bytes FROM _ts_dicts WHERE dict_id = ?1 LIMIT 1;";

    public const string CheckDictsTableSql =
        "SELECT 1 FROM sqlite_schema WHERE type = 'table' AND name = '_ts_dicts' LIMIT 1;";

    private static readonly ConcurrentDictionary<ulong, DictionaryEntry> Dictionaries = new();
    private static readonly Lock DictionaryEvictionLock = new();
    private static long _dictionaryBytes;

    private static readonly Lock CodecPoolLock = new();
    private static readonly CodecState?[] CodecPool = new CodecState?[Math.Clamp(Environment.ProcessorCount * 2, 8, 64)];
    private static int _codecPoolCount;

    private sealed class DictionaryEntry(ulong id, byte[] bytes, long lastUsedTicks)
    {
        public readonly ulong Id = id;
        public readonly byte[] Bytes = bytes;
        public long LastUsedTicks = lastUsedTicks;
    }

    private sealed class CodecState : IDisposable
    {
        public readonly Compressor PlainCompressor = CreatePlainCompressor();
        public readonly Compressor VectorCompressor = CreateVectorCompressor();
        public readonly Decompressor PlainDecompressor = new();
        public Compressor? DictCompressor;
        public ulong DictCompressorId;
        public Decompressor? DictDecompressor;
        public ulong DictDecompressorId;

        public void Dispose()
        {
            PlainCompressor.Dispose();
            VectorCompressor.Dispose();
            PlainDecompressor.Dispose();
            DictCompressor?.Dispose();
            DictDecompressor?.Dispose();
        }
    }

    private static Compressor CreatePlainCompressor()
    {
        var comp = new Compressor(DefaultPlainCompressionLevel);
        comp.SetParameter(ZSTD_cParameter.ZSTD_c_checksumFlag, 1);
        return comp;
    }

    private static Compressor CreateVectorCompressor()
    {
        var comp = new Compressor(DefaultVectorCompressionLevel);
        comp.SetParameter(ZSTD_cParameter.ZSTD_c_contentSizeFlag, 0);
        return comp;
    }

    private static Compressor CreateDictCompressor(byte[] dictBytes)
    {
        var comp = new Compressor(DefaultCompressionLevel);
        try
        {
            comp.SetParameter(ZSTD_cParameter.ZSTD_c_dictIDFlag, 0);
            comp.LoadDictionary(dictBytes);
            return comp;
        }
        catch
        {
            comp.Dispose();
            throw;
        }
    }

    private static CodecState RentCodecState()
    {
        lock (CodecPoolLock)
        {
            if (_codecPoolCount > 0)
            {
                var index = --_codecPoolCount;
                var state = CodecPool[index]!;
                CodecPool[index] = null;
                return state;
            }
        }

        return new CodecState();
    }

    private static void ReturnCodecState(CodecState state)
    {
        lock (CodecPoolLock)
        {
            if (_codecPoolCount < CodecPool.Length)
            {
                CodecPool[_codecPoolCount++] = state;
                return;
            }
        }

        state.Dispose();
    }

    private static void TouchEntry(DictionaryEntry entry, long nowTicks)
    {
        if (Volatile.Read(ref entry.LastUsedTicks) != nowTicks)
        {
            Volatile.Write(ref entry.LastUsedTicks, nowTicks);
        }
    }

    private static void EvictDictionariesIfNeeded(ulong protectedId)
    {
        lock (DictionaryEvictionLock)
        {
            if (Dictionaries.Count <= MaxRegisteredDictionaries && Volatile.Read(ref _dictionaryBytes) <= MaxRegisteredDictionaryBytes)
            {
                return;
            }

            var snapshot = new List<(DictionaryEntry Entry, long LastUsedTicks)>(Dictionaries.Count);
            foreach (var pair in Dictionaries)
            {
                if (pair.Key != protectedId)
                {
                    var entry = pair.Value;
                    snapshot.Add((entry, Volatile.Read(ref entry.LastUsedTicks)));
                }
            }

            snapshot.Sort(static (a, b) => a.LastUsedTicks.CompareTo(b.LastUsedTicks));
            for (var i = 0; i < snapshot.Count; i++)
            {
                if (Dictionaries.Count <= EvictionTargetDictionaries && Volatile.Read(ref _dictionaryBytes) <= EvictionTargetDictionaryBytes)
                {
                    break;
                }

                var victim = snapshot[i].Entry;
                if (Dictionaries.TryRemove(new KeyValuePair<ulong, DictionaryEntry>(victim.Id, victim)))
                {
                    Interlocked.Add(ref _dictionaryBytes, -victim.Bytes.Length);
                }
            }
        }
    }

    public static ulong ComputeDictId(ReadOnlySpan<byte> dictBytes)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(dictBytes, hash);
        var id = BinaryPrimitives.ReadUInt64LittleEndian(hash);
        return id == 0 ? 1UL : id;
    }

    public static ulong RegisterDictionary(byte[] dictBytes)
    {
        var id = ComputeDictId(dictBytes);
        RegisterDictionary(id, dictBytes);
        return id;
    }

    public static void RegisterDictionary(ulong dictId, byte[] dictBytes)
    {
        if (dictId == 0 || dictBytes.Length == 0 || dictBytes.Length > MaxRegisteredDictionaryBytes)
        {
            return;
        }

        var now = Environment.TickCount64;
        if (Dictionaries.TryGetValue(dictId, out var existing))
        {
            TouchEntry(existing, now);
            return;
        }

        var candidate = new DictionaryEntry(dictId, dictBytes, now);
        if (Dictionaries.TryAdd(dictId, candidate))
        {
            var totalBytes = Interlocked.Add(ref _dictionaryBytes, dictBytes.Length);
            if (Dictionaries.Count > MaxRegisteredDictionaries || totalBytes > MaxRegisteredDictionaryBytes)
            {
                EvictDictionariesIfNeeded(dictId);
            }
        }
        else if (Dictionaries.TryGetValue(dictId, out existing))
        {
            TouchEntry(existing, now);
        }
    }

    public static bool TryGetDictionary(ulong dictId, out byte[] dictBytes)
    {
        if (Dictionaries.TryGetValue(dictId, out var entry))
        {
            TouchEntry(entry, Environment.TickCount64);
            dictBytes = entry.Bytes;
            return true;
        }

        dictBytes = [];
        return false;
    }

    public static bool TryReadDictId(ReadOnlySpan<byte> data, out ulong dictId)
    {
        if (IsDictZstd(data))
        {
            dictId = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(4, 8));
            return dictId != 0;
        }

        dictId = 0;
        return false;
    }

    public static bool TryTrainDictionary(IReadOnlyList<byte[]> samples, out ulong dictId, out byte[] dictBytes, int maxBytes = DefaultDictionaryBytes)
    {
        dictId = 0;
        dictBytes = [];
        if (samples.Count < 16 || maxBytes < MinDictionaryBytes)
        {
            return false;
        }

        long total = 0;
        for (var i = 0; i < samples.Count; i++)
        {
            total += samples[i].Length;
        }

        if (total < MinDictionaryTotalSampleBytes)
        {
            return false;
        }

        try
        {
            var upper = Math.Min(maxBytes, (int)Math.Min(int.MaxValue, total / 2));
            if (upper < MinDictionaryBytes)
            {
                return false;
            }

            var capacity = (int)Math.Clamp(total / 4, MinDictionaryBytes, upper);
            var trained = DictBuilder.TrainFromBuffer(samples, capacity);
            if (trained.Length < 64)
            {
                return false;
            }

            dictId = RegisterDictionary(trained);
            dictBytes = trained;
            return true;
        }
        catch (ZstdException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public static bool IsEncodedBlob(ReadOnlySpan<byte> data) =>
        IsStandaloneZstd(data) || IsDictZstd(data) || IsBinaryVector(data);

    public static bool IsStandaloneZstd(ReadOnlySpan<byte> data) =>
        data.Length > StandaloneHeaderBytes + 4
        && data.StartsWith(StandaloneMagic)
        && (data[StandaloneHeaderBytes + 4] & 4) != 0
        && BinaryPrimitives.ReadInt32LittleEndian(data.Slice(4, 4)) is > 0 and <= MaxDecompressedBytes;

    public static bool IsDictZstd(ReadOnlySpan<byte> data) =>
        data.Length > DictHeaderBytes
        && data[0] == TagZstdDict
        && data[1] == (byte)'T'
        && data[2] == (byte)'S'
        && data[3] == (byte)'Z';

    public static bool TryEncodeJson(ReadOnlySpan<byte> utf8Json, ulong dictId, out byte[] encoded)
    {
        if (TryEncodeVectorJson(utf8Json, out encoded))
        {
            return true;
        }

        if (dictId != 0 && TryGetDictionary(dictId, out var dictBytes))
        {
            if (utf8Json.Length >= MinDictCompressBytes && TryCompressWithDict(utf8Json, dictId, dictBytes, out encoded))
            {
                return true;
            }
        }

        if (utf8Json.Length >= MinStandaloneCompressBytes && TryCompressStandalone(utf8Json, out encoded))
        {
            return true;
        }

        encoded = [];
        return false;
    }

    public static bool TryCompressStandalone(ReadOnlySpan<byte> raw, out byte[] encoded, int minBytes = MinStandaloneCompressBytes)
    {
        encoded = [];
        if (raw.Length < minBytes || raw.Length > MaxDecompressedBytes)
        {
            return false;
        }

        var maxCompressed = Compressor.GetCompressBound(raw.Length);
        var rented = ArrayPool<byte>.Shared.Rent(StandaloneHeaderBytes + maxCompressed);
        var state = RentCodecState();
        try
        {
            StandaloneMagic.CopyTo(rented);
            BinaryPrimitives.WriteInt32LittleEndian(rented.AsSpan(4, 4), raw.Length);
            var written = state.PlainCompressor.Wrap(raw, rented.AsSpan(StandaloneHeaderBytes, maxCompressed));
            var total = StandaloneHeaderBytes + written;
            if (total >= raw.Length)
            {
                return false;
            }

            encoded = new byte[total];
            Buffer.BlockCopy(rented, 0, encoded, 0, total);
            return true;
        }
        catch (ZstdException)
        {
            return false;
        }
        finally
        {
            ReturnCodecState(state);
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static bool TryCompressWithDict(ReadOnlySpan<byte> raw, ulong dictId, byte[] dictBytes, out byte[] encoded)
    {
        encoded = [];
        var maxCompressed = Compressor.GetCompressBound(raw.Length);
        var rented = ArrayPool<byte>.Shared.Rent(DictHeaderBytes + maxCompressed);
        var state = RentCodecState();
        try
        {
            if (state.DictCompressor is null || state.DictCompressorId != dictId)
            {
                var comp = CreateDictCompressor(dictBytes);
                state.DictCompressor?.Dispose();
                state.DictCompressor = comp;
                state.DictCompressorId = dictId;
            }

            rented[0] = TagZstdDict;
            rented[1] = (byte)'T';
            rented[2] = (byte)'S';
            rented[3] = (byte)'Z';
            BinaryPrimitives.WriteUInt64LittleEndian(rented.AsSpan(4, 8), dictId);
            var written = state.DictCompressor.Wrap(raw, rented.AsSpan(DictHeaderBytes, maxCompressed));
            var total = DictHeaderBytes + written;
            if (total >= raw.Length)
            {
                return false;
            }

            encoded = new byte[total];
            Buffer.BlockCopy(rented, 0, encoded, 0, total);
            return true;
        }
        catch (ZstdException)
        {
            return false;
        }
        finally
        {
            ReturnCodecState(state);
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public static bool TryDecodeToUtf8(ReadOnlySpan<byte> data, out byte[] utf8)
    {
        utf8 = [];
        if (IsStandaloneZstd(data))
        {
            var length = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(4, 4));
            var state = RentCodecState();
            try
            {
                var buffer = new byte[length];
                if (state.PlainDecompressor.TryUnwrap(data.Slice(StandaloneHeaderBytes), buffer, out var written) && written == length)
                {
                    utf8 = buffer;
                    return true;
                }

                return false;
            }
            catch (ZstdException)
            {
                return false;
            }
            finally
            {
                ReturnCodecState(state);
            }
        }

        if (IsDictZstd(data))
        {
            var dictId = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(4, 8));
            if (!TryGetDictionary(dictId, out var dictBytes))
            {
                return false;
            }

            var state = RentCodecState();
            try
            {
                if (state.DictDecompressor is null || state.DictDecompressorId != dictId)
                {
                    var decomp = new Decompressor();
                    try
                    {
                        decomp.LoadDictionary(dictBytes);
                    }
                    catch
                    {
                        decomp.Dispose();
                        throw;
                    }

                    state.DictDecompressor?.Dispose();
                    state.DictDecompressor = decomp;
                    state.DictDecompressorId = dictId;
                }

                return TryDecompress(data.Slice(DictHeaderBytes), state.DictDecompressor, out utf8);
            }
            catch (ZstdException)
            {
                return false;
            }
            finally
            {
                ReturnCodecState(state);
            }
        }

        if (IsBinaryVector(data))
        {
            var writer = new ArrayBufferWriter<byte>(256);
            if (!TryWriteBinaryVectorJson(data, writer))
            {
                return false;
            }

            utf8 = writer.WrittenSpan.ToArray();
            return true;
        }

        return false;
    }

    public static bool TryDecodeToUtf8(ReadOnlySpan<byte> data, ArrayBufferWriter<byte> writer)
    {
        if (IsBinaryVector(data))
        {
            return TryWriteBinaryVectorJson(data, writer);
        }

        if (!TryDecodeToUtf8(data, out var decoded))
        {
            return false;
        }

        var span = writer.GetSpan(decoded.Length);
        decoded.CopyTo(span);
        writer.Advance(decoded.Length);
        return true;
    }

    public static string DecodeStringOrRaw(ReadOnlySpan<byte> data) =>
        TryDecodeToUtf8(data, out var decoded)
            ? Encoding.UTF8.GetString(decoded)
            : Encoding.UTF8.GetString(data);

    public static string DecodeStringOrRaw(object? value) => value switch
    {
        null or DBNull => string.Empty,
        string s => s,
        byte[] b => DecodeStringOrRaw(b),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
    };

    public static byte[] DecodeUtf8OrRaw(ReadOnlySpan<byte> data) =>
        TryDecodeToUtf8(data, out var decoded) ? decoded : data.ToArray();

    private static bool TryDecompress(ReadOnlySpan<byte> frame, Decompressor decompressor, out byte[] raw)
    {
        raw = [];
        try
        {
            var expected = Decompressor.GetDecompressedSize(frame);
            if (expected > 0 && expected <= (ulong)MaxDecompressedBytes)
            {
                var buffer = new byte[(int)expected];
                var written = decompressor.Unwrap(frame, buffer);
                if (written == buffer.Length)
                {
                    raw = buffer;
                    return true;
                }

                raw = buffer.AsSpan(0, written).ToArray();
                return true;
            }

            var unwrapped = decompressor.Unwrap(frame);
            if (unwrapped.Length > MaxDecompressedBytes)
            {
                return false;
            }

            raw = unwrapped.ToArray();
            return true;
        }
        catch (ZstdException)
        {
            return false;
        }
    }

    public static async ValueTask<Dictionary<string, ulong>> LoadDictionariesAsync(SqliteConnection conn, SqliteTransaction? tx, CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, ulong>(StringComparer.Ordinal);
        var exists = await SqliteAdapter.ScalarAsync(conn, tx, CheckDictsTableSql, [], cancellationToken).ConfigureAwait(false);
        if (exists is not SqliteScalarValue { Value: long })
        {
            return result;
        }

        var rows = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            SelectAllDictsSql,
            [],
            static reader => (DictId: unchecked((ulong)reader.GetInt64(0)), Collection: reader.GetString(1), Bytes: (byte[])reader.GetValue(2)),
            cancellationToken).ConfigureAwait(false);
        if (rows is IReadOnlyList<(ulong DictId, string Collection, byte[] Bytes)> found)
        {
            for (var i = 0; i < found.Count; i++)
            {
                var row = found[i];
                RegisterDictionary(row.DictId, row.Bytes);
                result[row.Collection] = row.DictId;
            }
        }

        return result;
    }

    public static bool TryLoadDictionaryRaw(SQLitePCL.sqlite3 db, ulong dictId)
    {
        if (dictId == 0 || SQLitePCL.raw.sqlite3_prepare_v2(db, SelectDictByIdSql, out var stmt) != SQLitePCL.raw.SQLITE_OK)
        {
            return false;
        }

        try
        {
            if (SQLitePCL.raw.sqlite3_bind_int64(stmt, 1, unchecked((long)dictId)) != SQLitePCL.raw.SQLITE_OK
                || SQLitePCL.raw.sqlite3_step(stmt) != SQLitePCL.raw.SQLITE_ROW)
            {
                return false;
            }

            var bytes = SQLitePCL.raw.sqlite3_column_blob(stmt, 0);
            if (bytes.IsEmpty)
            {
                return false;
            }

            RegisterDictionary(dictId, bytes.ToArray());
            return true;
        }
        finally
        {
            stmt.Dispose();
        }
    }

    public static void LoadDictionariesRaw(SQLitePCL.sqlite3 db, Dictionary<string, ulong>? perCollection = null)
    {
        if (SQLitePCL.raw.sqlite3_prepare_v2(db, CheckDictsTableSql, out var checkStmt) != SQLitePCL.raw.SQLITE_OK)
        {
            return;
        }

        var hasTable = false;
        try
        {
            hasTable = SQLitePCL.raw.sqlite3_step(checkStmt) == SQLitePCL.raw.SQLITE_ROW;
        }
        finally
        {
            checkStmt.Dispose();
        }

        if (!hasTable || SQLitePCL.raw.sqlite3_prepare_v2(db, SelectAllDictsSql, out var stmt) != SQLitePCL.raw.SQLITE_OK)
        {
            return;
        }

        try
        {
            while (SQLitePCL.raw.sqlite3_step(stmt) == SQLitePCL.raw.SQLITE_ROW)
            {
                var dictId = unchecked((ulong)SQLitePCL.raw.sqlite3_column_int64(stmt, 0));
                var collection = SQLitePCL.raw.sqlite3_column_text(stmt, 1).utf8_to_string();
                var bytes = SQLitePCL.raw.sqlite3_column_blob(stmt, 2).ToArray();
                RegisterDictionary(dictId, bytes);
                if (perCollection is not null && !string.IsNullOrEmpty(collection))
                {
                    perCollection[collection] = dictId;
                }
            }
        }
        finally
        {
            stmt.Dispose();
        }
    }
}
