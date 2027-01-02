using System.Buffers;
using System.Buffers.Binary;
using SQLitePCL;
using TerraScale.Storage;
using ZstdSharp;
using ZstdSharp.Unsafe;

namespace TerraScale.Engine.Storage;

internal static class OpLogPayload
{
    private const int Limit = PayloadCodec.MaxDecompressedBytes;
    private const int Header = 8;
    private static ReadOnlySpan<byte> Magic => "TSZ1"u8;
    private static readonly BoundedPool<Compressor> Encoders = new(Math.Clamp(Environment.ProcessorCount, 2, 16), Encoder);
    private static readonly BoundedPool<Decompressor> Decoders = new(Math.Clamp(Environment.ProcessorCount, 2, 16), static () => new Decompressor());

    public const string Read = "CASE WHEN typeof(payload)='blob' THEN ts_unpack(payload) ELSE payload END";
    public const string ReadAliased = "(CASE WHEN typeof(o.payload)='blob' THEN ts_unpack(o.payload) ELSE o.payload END)";

    private static readonly bool Enabled = ResolveEnabled();

    private static bool ResolveEnabled()
    {
        if (!StorageFormatOptions.ResolveCompactStorage(hasPeers: false))
        {
            return false;
        }

        var raw = Environment.GetEnvironmentVariable("TS_OPLOG_COMPRESSION");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        return raw.Trim() is not ("0" or "false" or "FALSE" or "False" or "no" or "off" or "none");
    }

    public static string Insert(string kind, string payload) => Enabled
        ? $"CASE WHEN typeof({payload}) = 'text' AND {kind} IN ('doc_insert','doc_update','doc_upsert') AND length(CAST({payload} AS BLOB)) >= 128 THEN ts_pack({payload}) ELSE {payload} END"
        : payload;

    public static bool Register(sqlite3 db) =>
        raw.sqlite3_create_function(db, "ts_pack", 1, null, Pack) == raw.SQLITE_OK
        && raw.sqlite3_create_function(db, "ts_unpack", 1, null, Unpack) == raw.SQLITE_OK
        && raw.sqlite3_create_function(db, "ts_size", 1, null, Size) == raw.SQLITE_OK;

    private static Compressor Encoder()
    {
        var encoder = new Compressor(1);
        encoder.SetParameter(ZSTD_cParameter.ZSTD_c_checksumFlag, 1);
        return encoder;
    }

    private static void Pack(sqlite3_context context, object? state, sqlite3_value[] args)
    {
        try
        {
            var input = raw.sqlite3_value_blob(args[0]);
            if (input.Length is >= 128 and <= Limit)
            {
                var buffer = ArrayPool<byte>.Shared.Rent(Compressor.GetCompressBound(input.Length) + Header);
                var encoder = Encoders.Rent();
                try
                {
                    var n = encoder.Wrap(input, buffer.AsSpan(Header));
                    if (n + Header <= input.Length - input.Length / 8)
                    {
                        Magic.CopyTo(buffer);
                        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(4), input.Length);
                        raw.sqlite3_result_blob(context, buffer.AsSpan(0, n + Header));
                        return;
                    }
                }
                finally { Encoders.Return(encoder); ArrayPool<byte>.Shared.Return(buffer); }
            }
            raw.sqlite3_result_text(context, input);
        }
        catch (Exception) { raw.sqlite3_result_error(context, "Could not encode replication data."); }
    }

    private static int Length(ReadOnlySpan<byte> input) =>
        input.Length > Header + 4 && input.StartsWith(Magic) && (input[Header + 4] & 4) != 0 ? BinaryPrimitives.ReadInt32LittleEndian(input[4..]) : 0;

    private static void Size(sqlite3_context context, object? state, sqlite3_value[] args)
    {
        try
        {
            var length = Length(raw.sqlite3_value_blob(args[0]));
            if (length is >= 1 and <= Limit) { raw.sqlite3_result_int(context, length); return; }
        }
        catch (Exception) { }
        raw.sqlite3_result_error(context, "Invalid replication payload size.");
    }

    private static void Unpack(sqlite3_context context, object? state, sqlite3_value[] args)
    {
        try
        {
            var input = raw.sqlite3_value_blob(args[0]);
            var length = Length(input);
            if (length is >= 1 and <= Limit)
            {
                var buffer = ArrayPool<byte>.Shared.Rent(length);
                var decoder = Decoders.Rent();
                try
                {
                    var output = buffer.AsSpan(0, length);
                    if (decoder.TryUnwrap(input[Header..], output, out var written) && written == length)
                    {
                        raw.sqlite3_result_text(context, output);
                        return;
                    }
                }
                finally { Decoders.Return(decoder); ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
            }
        }
        catch (Exception) { }
        raw.sqlite3_result_error(context, "Invalid compressed replication payload.");
    }
}
