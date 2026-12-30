using System.Buffers;
using System.Buffers.Binary;
using System.Text.Json;

namespace TerraScale.Server.Features.Replication;

internal static class ReplicationDelta
{
    private static ReadOnlySpan<byte> Magic => "TSD1"u8;
    internal const int MinimumFrameBytes = 64 * 1024;
    private const int MinimumMatch = 4096;
    private const int HeaderSize = 8;
    private const int RecordSize = 12;
    private const int MaxCopies = 2048;

    public static EncodedReplicationPayload? Encode(ReadOnlySpan<byte> json)
    {
        if (json.Length < MinimumFrameBytes || json.Length > ReplicationCompression.MaxControlBytes) { return null; }
        var reader = new Utf8JsonReader(json);
        var previous = ReadOnlySpan<byte>.Empty;
        var previousStart = 0;
        var cursor = 0;
        var copies = 0;
        ArrayBufferWriter<byte>? output = null;
        while (reader.Read())
        {
            if (reader.TokenType != JsonTokenType.PropertyName || !reader.ValueTextEquals("payload"u8)
                || !reader.Read() || reader.TokenType != JsonTokenType.String || reader.ValueSpan.Length < MinimumMatch)
            {
                continue;
            }

            var value = reader.ValueSpan;
            var start = (int)reader.TokenStartIndex + 1;
            var prefix = previous.CommonPrefixLength(value);
            var suffix = 0;
            var limit = Math.Min(previous.Length, value.Length) - prefix;
            while (suffix < limit && previous[^(suffix + 1)] == value[^(suffix + 1)]) { suffix++; }
            if (prefix >= MinimumMatch)
            {
                Copy(ref output, json, ref cursor, start, previousStart, prefix);
                copies++;
            }

            if (suffix >= MinimumMatch)
            {
                Copy(ref output, json, ref cursor, start + value.Length - suffix, previousStart + previous.Length - suffix, suffix);
                copies++;
            }

            if (copies > MaxCopies) { return null; }
            previousStart = start;
            previous = value;
        }

        if (output is null) { return null; }
        output.Write(json[cursor..]);
        var frame = output.WrittenSpan;
        return new EncodedReplicationPayload(
            ReplicationCompression.TryCompressSmaller(frame, out var wire) ? wire : frame.ToArray(), frame.Length);
    }

    private static void Copy(ref ArrayBufferWriter<byte>? output, ReadOnlySpan<byte> json, ref int cursor, int start, int offset, int length)
    {
        if (output is null)
        {
            output = new ArrayBufferWriter<byte>();
            output.Write(Magic);
            BinaryPrimitives.WriteInt32LittleEndian(output.GetSpan(4), json.Length);
            output.Advance(4);
        }

        var record = output.GetSpan(RecordSize);
        BinaryPrimitives.WriteInt32LittleEndian(record, start - cursor);
        BinaryPrimitives.WriteInt32LittleEndian(record[4..], offset);
        BinaryPrimitives.WriteInt32LittleEndian(record[8..], length);
        output.Advance(RecordSize);
        output.Write(json[cursor..start]);
        cursor = start + length;
    }

    public static bool TryExpand(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> json)
    {
        json = input;
        if (!input.StartsWith(Magic)) { return true; }
        if (input.Length < HeaderSize) { return false; }
        var size = BinaryPrimitives.ReadInt32LittleEndian(input[4..]);
        if (size <= input.Length || size > ReplicationCompression.MaxControlBytes) { return false; }
        input = input[HeaderSize..];
        byte[]? buffer = null;
        var written = 0;
        var copies = 0;
        while (input.Length < size - written)
        {
            if (input.Length < RecordSize || ++copies > MaxCopies) { return false; }
            var literal = BinaryPrimitives.ReadInt32LittleEndian(input);
            var offset = BinaryPrimitives.ReadInt32LittleEndian(input[4..]);
            var length = BinaryPrimitives.ReadInt32LittleEndian(input[8..]);
            input = input[RecordSize..];
            if (literal < 0 || literal > input.Length || length < MinimumMatch || length > size - written - literal
                || offset < 0 || offset > written + literal - length)
            {
                return false;
            }

            buffer ??= new byte[size];
            input[..literal].CopyTo(buffer.AsSpan(written));
            input = input[literal..];
            written += literal;
            buffer.AsSpan(offset, length).CopyTo(buffer.AsSpan(written));
            written += length;
        }

        if (buffer is null || input.Length != size - written) { return false; }
        input.CopyTo(buffer.AsSpan(written));
        json = buffer;
        return true;
    }
}
