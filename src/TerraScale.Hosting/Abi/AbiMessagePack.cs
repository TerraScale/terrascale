using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;

namespace TerraScale.Hosting;

public readonly record struct AbiOk;
public sealed record AbiEncoded(byte[] Bytes);
public readonly union AbiTranscodeResult(AbiOk, AbiMalformed);
public readonly union AbiEncodeResult(AbiEncoded, AbiMalformed);

public static class AbiMessagePack
{
    public const int MaxDepth = AbiFrame.MaxDepth;
    private const int InlineKeyLimit = 16;

    public static AbiTranscodeResult Decode(ReadOnlySpan<byte> source, Utf8JsonWriter writer, int maxDepth = MaxDepth)
    {
        ArgumentNullException.ThrowIfNull(writer);
        if (maxDepth < 1) { return new AbiMalformed("Maximum depth must be positive."); }
        if (source.IsEmpty) { return new AbiMalformed("MessagePack input is empty."); }

        var decoder = new Decoder(source, writer, maxDepth);
        var error = decoder.ReadValue(0);
        if (error is not null) { return new AbiMalformed(error); }
        if (decoder.Position != source.Length) { return new AbiMalformed("Trailing bytes after MessagePack value."); }
        return new AbiOk();
    }

    public static AbiTranscodeResult Encode(JsonElement value, IBufferWriter<byte> writer, int maxDepth = MaxDepth)
    {
        ArgumentNullException.ThrowIfNull(writer);
        if (maxDepth < 1) { return new AbiMalformed("Maximum depth must be positive."); }

        var error = new Encoder(writer, maxDepth).WriteValue(value, 0);
        return error is null ? new AbiOk() : new AbiMalformed(error);
    }

    public static AbiEncodeResult EncodeBytes(JsonElement value, int maxDepth = MaxDepth)
    {
        using var buffer = new PooledBufferWriter(256);
        return Encode(value, buffer, maxDepth) switch
        {
            AbiOk => new AbiEncoded(buffer.WrittenSpan.ToArray()),
            AbiMalformed malformed => malformed,
        };
    }

    internal static AbiTranscodeResult DecodeObjectToJson(ReadOnlySpan<byte> source, Utf8JsonWriter writer, int maxDepth)
    {
        if (source.IsEmpty) { return new AbiMalformed("Frame meta is empty."); }
        byte first = source[0];
        if ((first & 0xf0) != 0x80 && first != 0xde && first != 0xdf)
        {
            return new AbiMalformed("Frame meta must be a map.");
        }

        return Decode(source, writer, maxDepth);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsValidUtf8Fast(ReadOnlySpan<byte> bytes) =>
        Ascii.IsValid(bytes) || Utf8.IsValid(bytes);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int HashUtf8Bytes(ReadOnlySpan<byte> bytes)
    {
        var hasher = new HashCode();
        hasher.AddBytes(bytes);
        return hasher.ToHashCode();
    }

    private ref struct Decoder(ReadOnlySpan<byte> source, Utf8JsonWriter writer, int maxDepth)
    {
        private readonly ReadOnlySpan<byte> source = source;
        private readonly Utf8JsonWriter writer = writer;
        private readonly int maxDepth = maxDepth;
        private int pos;

        public readonly int Position => pos;

        public string? ReadValue(int depth)
        {
            if (pos >= source.Length) { return "Unexpected end of MessagePack input."; }
            byte marker = source[pos++];

            if (marker <= 0x7f) { writer.WriteNumberValue(marker); return null; }
            if (marker >= 0xe0) { writer.WriteNumberValue((sbyte)marker); return null; }
            if ((marker & 0xe0) == 0xa0) { return ReadStringBody((uint)(marker & 0x1f), isKey: false); }
            if ((marker & 0xf0) == 0x90) { return ReadArray((uint)(marker & 0x0f), depth); }
            if ((marker & 0xf0) == 0x80) { return ReadMap((uint)(marker & 0x0f), depth); }

            return marker switch
            {
                0xc0 => OkNull(),
                0xc1 => "Invalid MessagePack format byte 0xc1.",
                0xc2 => OkBool(false),
                0xc3 => OkBool(true),
                0xc4 or 0xc5 or 0xc6 => "Binary values are not allowed in meta.",
                0xc7 or 0xc8 or 0xc9 or 0xd4 or 0xd5 or 0xd6 or 0xd7 or 0xd8 => "Extension values are not allowed in meta.",
                0xca => ReadFloat32(),
                0xcb => ReadFloat64(),
                0xcc => TryTake(1, out var b) ? OkUInt(b[0]) : "Truncated uint8 value.",
                0xcd => TryTake(2, out var b) ? OkUInt(BinaryPrimitives.ReadUInt16BigEndian(b)) : "Truncated uint16 value.",
                0xce => TryTake(4, out var b) ? OkUInt(BinaryPrimitives.ReadUInt32BigEndian(b)) : "Truncated uint32 value.",
                0xcf => TryTake(8, out var b) ? OkUInt(BinaryPrimitives.ReadUInt64BigEndian(b)) : "Truncated uint64 value.",
                0xd0 => TryTake(1, out var b) ? OkInt((sbyte)b[0]) : "Truncated int8 value.",
                0xd1 => TryTake(2, out var b) ? OkInt(BinaryPrimitives.ReadInt16BigEndian(b)) : "Truncated int16 value.",
                0xd2 => TryTake(4, out var b) ? OkInt(BinaryPrimitives.ReadInt32BigEndian(b)) : "Truncated int32 value.",
                0xd3 => TryTake(8, out var b) ? OkInt(BinaryPrimitives.ReadInt64BigEndian(b)) : "Truncated int64 value.",
                0xd9 => TryTake(1, out var b) ? ReadStringBody(b[0], isKey: false) : "Truncated str8 length.",
                0xda => TryTake(2, out var b) ? ReadStringBody(BinaryPrimitives.ReadUInt16BigEndian(b), isKey: false) : "Truncated str16 length.",
                0xdb => TryTake(4, out var b) ? ReadStringBody(BinaryPrimitives.ReadUInt32BigEndian(b), isKey: false) : "Truncated str32 length.",
                0xdc => TryTake(2, out var b) ? ReadArray(BinaryPrimitives.ReadUInt16BigEndian(b), depth) : "Truncated array16 length.",
                0xdd => TryTake(4, out var b) ? ReadArray(BinaryPrimitives.ReadUInt32BigEndian(b), depth) : "Truncated array32 length.",
                0xde => TryTake(2, out var b) ? ReadMap(BinaryPrimitives.ReadUInt16BigEndian(b), depth) : "Truncated map16 length.",
                0xdf => TryTake(4, out var b) ? ReadMap(BinaryPrimitives.ReadUInt32BigEndian(b), depth) : "Truncated map32 length.",
                _ => "Unsupported MessagePack format byte.",
            };
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private string? OkNull() { writer.WriteNullValue(); return null; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private string? OkBool(bool v) { writer.WriteBooleanValue(v); return null; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private string? OkUInt(ulong v) { writer.WriteNumberValue(v); return null; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private string? OkInt(long v) { writer.WriteNumberValue(v); return null; }

        private string? ReadFloat32()
        {
            if (!TryTake(4, out var bytes)) { return "Truncated float32 value."; }
            float value = BinaryPrimitives.ReadSingleBigEndian(bytes);
            if (!float.IsFinite(value)) { return "Non-finite float32 values are not allowed."; }
            writer.WriteNumberValue(value);
            return null;
        }

        private string? ReadFloat64()
        {
            if (!TryTake(8, out var bytes)) { return "Truncated float64 value."; }
            double value = BinaryPrimitives.ReadDoubleBigEndian(bytes);
            if (!double.IsFinite(value)) { return "Non-finite float64 values are not allowed."; }
            writer.WriteNumberValue(value);
            return null;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private string? ReadStringBody(uint length, bool isKey)
        {
            if (!TryTakeString(length, out int start, out int len)) { return "Truncated MessagePack string."; }
            var bytes = source.Slice(start, len);
            if (!IsValidUtf8Fast(bytes)) { return "Invalid UTF-8 in MessagePack string."; }
            if (isKey) { writer.WritePropertyName(bytes); } else { writer.WriteStringValue(bytes); }
            return null;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private string? ReadKeySpan(out int start, out int length)
        {
            start = 0;
            length = 0;
            if (pos >= source.Length) { return "Unexpected end of MessagePack map key."; }

            byte marker = source[pos++];
            uint len;
            if ((marker & 0xe0) == 0xa0)
            {
                len = (uint)(marker & 0x1f);
            }
            else if (marker == 0xd9)
            {
                if (!TryTake(1, out var b)) { return "Truncated map key str8 length."; }
                len = b[0];
            }
            else if (marker == 0xda)
            {
                if (!TryTake(2, out var b)) { return "Truncated map key str16 length."; }
                len = BinaryPrimitives.ReadUInt16BigEndian(b);
            }
            else if (marker == 0xdb)
            {
                if (!TryTake(4, out var b)) { return "Truncated map key str32 length."; }
                len = BinaryPrimitives.ReadUInt32BigEndian(b);
            }
            else
            {
                return "MessagePack map key must be a string.";
            }

            if (!TryTakeString(len, out start, out length)) { return "Truncated MessagePack map key."; }
            if (!IsValidUtf8Fast(source.Slice(start, length))) { return "Invalid UTF-8 in MessagePack map key."; }
            return null;
        }

        private string? ReadArray(uint count, int depth)
        {
            if (depth >= maxDepth) { return "MessagePack nesting exceeds maximum depth."; }
            if (count > (uint)(source.Length - pos)) { return "MessagePack array length exceeds remaining input."; }

            writer.WriteStartArray();
            int nextDepth = depth + 1;
            for (uint i = 0; i < count; i++)
            {
                var error = ReadValue(nextDepth);
                if (error is not null) { return error; }
            }

            writer.WriteEndArray();
            return null;
        }

        private string? ReadMap(uint count, int depth)
        {
            if (depth >= maxDepth) { return "MessagePack nesting exceeds maximum depth."; }
            if (count > (uint)((source.Length - pos) / 2)) { return "MessagePack map length exceeds remaining input."; }

            writer.WriteStartObject();
            int nextDepth = depth + 1;

            if (count <= InlineKeyLimit)
            {
                Span<int> starts = stackalloc int[(int)count];
                Span<int> lengths = stackalloc int[(int)count];
                for (int i = 0; i < (int)count; i++)
                {
                    var keyError = ReadKeySpan(out int start, out int length);
                    if (keyError is not null) { return keyError; }

                    var keyBytes = source.Slice(start, length);
                    for (int j = 0; j < i; j++)
                    {
                        if (lengths[j] == length && source.Slice(starts[j], length).SequenceEqual(keyBytes))
                        {
                            return "Duplicate key in MessagePack map.";
                        }
                    }

                    starts[i] = start;
                    lengths[i] = length;
                    writer.WritePropertyName(keyBytes);
                    var valueError = ReadValue(nextDepth);
                    if (valueError is not null) { return valueError; }
                }
            }
            else
            {
                var seen = new KeySpanSet(source);
                try
                {
                    for (uint i = 0; i < count; i++)
                    {
                        var keyError = ReadKeySpan(out int start, out int length);
                        if (keyError is not null) { return keyError; }
                        if (!seen.TryAdd(start, length)) { return "Duplicate key in MessagePack map."; }

                        writer.WritePropertyName(source.Slice(start, length));
                        var valueError = ReadValue(nextDepth);
                        if (valueError is not null) { return valueError; }
                    }
                }
                finally
                {
                    seen.Dispose();
                }
            }

            writer.WriteEndObject();
            return null;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryTake(int count, out ReadOnlySpan<byte> slice)
        {
            if (count > source.Length - pos) { slice = default; return false; }
            slice = source.Slice(pos, count);
            pos += count;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryTakeString(uint count, out int start, out int length)
        {
            if (count > (uint)(source.Length - pos)) { start = 0; length = 0; return false; }
            start = pos;
            length = (int)count;
            pos += length;
            return true;
        }
    }

    private ref struct KeySpanSet(ReadOnlySpan<byte> source)
    {
        private readonly ReadOnlySpan<byte> source = source;
        private int[] buckets = ArrayPool<int>.Shared.Rent(64);
        private int[] starts = ArrayPool<int>.Shared.Rent(32);
        private int[] lengths = ArrayPool<int>.Shared.Rent(32);
        private int[] hashes = ArrayPool<int>.Shared.Rent(32);
        private int bucketCapacity = 64;
        private bool initialized;
        private int count;

        public bool TryAdd(int start, int length)
        {
            if (!initialized)
            {
                Array.Clear(buckets, 0, bucketCapacity);
                initialized = true;
            }

            var key = source.Slice(start, length);
            int hash = HashUtf8Bytes(key);

            if ((count + 1) * 4 > bucketCapacity * 3) { Grow(); }

            int mask = bucketCapacity - 1;
            int slot = hash & mask;
            while (buckets[slot] != 0)
            {
                int idx = buckets[slot] - 1;
                if (hashes[idx] == hash && lengths[idx] == length && source.Slice(starts[idx], length).SequenceEqual(key))
                {
                    return false;
                }

                slot = (slot + 1) & mask;
            }

            if (count == starts.Length)
            {
                int next = starts.Length * 2;
                GrowArray(ref starts, count, next);
                GrowArray(ref lengths, count, next);
                GrowArray(ref hashes, count, next);
            }

            starts[count] = start;
            lengths[count] = length;
            hashes[count] = hash;
            buckets[slot] = count + 1;
            count++;
            return true;
        }

        public void Dispose()
        {
            ArrayPool<int>.Shared.Return(buckets);
            ArrayPool<int>.Shared.Return(starts);
            ArrayPool<int>.Shared.Return(lengths);
            ArrayPool<int>.Shared.Return(hashes);
        }

        private void Grow()
        {
            int newSize = bucketCapacity * 2;
            var newBuckets = ArrayPool<int>.Shared.Rent(newSize);
            Array.Clear(newBuckets, 0, newSize);
            int mask = newSize - 1;
            for (int i = 0; i < count; i++)
            {
                int slot = hashes[i] & mask;
                while (newBuckets[slot] != 0) { slot = (slot + 1) & mask; }
                newBuckets[slot] = i + 1;
            }

            ArrayPool<int>.Shared.Return(buckets);
            buckets = newBuckets;
            bucketCapacity = newSize;
        }

        private static void GrowArray(ref int[] array, int used, int nextSize)
        {
            var next = ArrayPool<int>.Shared.Rent(nextSize);
            array.AsSpan(0, used).CopyTo(next);
            ArrayPool<int>.Shared.Return(array);
            array = next;
        }
    }

    private readonly struct Encoder(IBufferWriter<byte> writer, int maxDepth)
    {
        private readonly IBufferWriter<byte> writer = writer;
        private readonly int maxDepth = maxDepth;

        public string? WriteValue(JsonElement element, int depth) => element.ValueKind switch
        {
            JsonValueKind.Null => WriteByte(0xc0),
            JsonValueKind.False => WriteByte(0xc2),
            JsonValueKind.True => WriteByte(0xc3),
            JsonValueKind.Number => WriteNumber(element),
            JsonValueKind.String => WriteJsonString(element),
            JsonValueKind.Array => WriteArray(element, depth),
            JsonValueKind.Object => WriteObject(element, depth),
            _ => "Unsupported JSON value kind.",
        };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private string? WriteByte(byte value)
        {
            var span = writer.GetSpan(1);
            span[0] = value;
            writer.Advance(1);
            return null;
        }

        private string? WriteNumber(JsonElement element)
        {
            if (element.TryGetInt64(out long i64))
            {
                if (i64 >= 0) { WriteUInt64((ulong)i64); } else { WriteNegativeInt64(i64); }
                return null;
            }

            if (element.TryGetUInt64(out ulong u64)) { WriteUInt64(u64); return null; }

            if (element.TryGetDouble(out double d))
            {
                if (!double.IsFinite(d)) { return "Non-finite floating-point numbers are not allowed."; }
                var span = writer.GetSpan(9);
                span[0] = 0xcb;
                BinaryPrimitives.WriteDoubleBigEndian(span.Slice(1, 8), d);
                writer.Advance(9);
                return null;
            }

            return "Unsupported JSON number.";
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteUInt64(ulong value)
        {
            if (value <= 0x7f) { WriteByte((byte)value); }
            else if (value <= byte.MaxValue) { var s = writer.GetSpan(2); s[0] = 0xcc; s[1] = (byte)value; writer.Advance(2); }
            else if (value <= ushort.MaxValue) { var s = writer.GetSpan(3); s[0] = 0xcd; BinaryPrimitives.WriteUInt16BigEndian(s.Slice(1, 2), (ushort)value); writer.Advance(3); }
            else if (value <= uint.MaxValue) { var s = writer.GetSpan(5); s[0] = 0xce; BinaryPrimitives.WriteUInt32BigEndian(s.Slice(1, 4), (uint)value); writer.Advance(5); }
            else { var s = writer.GetSpan(9); s[0] = 0xcf; BinaryPrimitives.WriteUInt64BigEndian(s.Slice(1, 8), value); writer.Advance(9); }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteNegativeInt64(long value)
        {
            if (value >= -32) { WriteByte((byte)(sbyte)value); }
            else if (value >= sbyte.MinValue) { var s = writer.GetSpan(2); s[0] = 0xd0; s[1] = (byte)(sbyte)value; writer.Advance(2); }
            else if (value >= short.MinValue) { var s = writer.GetSpan(3); s[0] = 0xd1; BinaryPrimitives.WriteInt16BigEndian(s.Slice(1, 2), (short)value); writer.Advance(3); }
            else if (value >= int.MinValue) { var s = writer.GetSpan(5); s[0] = 0xd2; BinaryPrimitives.WriteInt32BigEndian(s.Slice(1, 4), (int)value); writer.Advance(5); }
            else { var s = writer.GetSpan(9); s[0] = 0xd3; BinaryPrimitives.WriteInt64BigEndian(s.Slice(1, 8), value); writer.Advance(9); }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private string? WriteJsonString(JsonElement element)
        {
            var raw = JsonMarshal.GetRawUtf8Value(element);
            if (raw.Length >= 2)
            {
                var inner = raw.Slice(1, raw.Length - 2);
                if (inner.IndexOf((byte)'\\') < 0)
                {
                    WriteUtf8Span(inner);
                    return null;
                }
            }

            return WriteString(element.GetString()!);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteUtf8Span(ReadOnlySpan<byte> utf8)
        {
            int byteCount = utf8.Length;
            if (byteCount == 0) { WriteByte(0xa0); return; }

            int headerSize = byteCount <= 31 ? 1 : byteCount <= byte.MaxValue ? 2 : byteCount <= ushort.MaxValue ? 3 : 5;
            var span = writer.GetSpan(headerSize + byteCount);
            if (byteCount <= 31) { span[0] = (byte)(0xa0 | byteCount); }
            else if (byteCount <= byte.MaxValue) { span[0] = 0xd9; span[1] = (byte)byteCount; }
            else if (byteCount <= ushort.MaxValue) { span[0] = 0xda; BinaryPrimitives.WriteUInt16BigEndian(span.Slice(1, 2), (ushort)byteCount); }
            else { span[0] = 0xdb; BinaryPrimitives.WriteUInt32BigEndian(span.Slice(1, 4), (uint)byteCount); }

            utf8.CopyTo(span.Slice(headerSize));
            writer.Advance(headerSize + byteCount);
        }

        private string? WriteString(string value)
        {
            if (value.Length == 0) { return WriteByte(0xa0); }

            int byteCount = Encoding.UTF8.GetByteCount(value);
            int headerSize = byteCount <= 31 ? 1 : byteCount <= byte.MaxValue ? 2 : byteCount <= ushort.MaxValue ? 3 : 5;
            var span = writer.GetSpan(headerSize + byteCount);
            if (Utf8.FromUtf16(value, span.Slice(headerSize, byteCount), out _, out int written, replaceInvalidSequences: false) != OperationStatus.Done
                || written != byteCount)
            {
                return "Invalid UTF-16 string cannot be encoded as UTF-8.";
            }

            if (byteCount <= 31) { span[0] = (byte)(0xa0 | byteCount); }
            else if (byteCount <= byte.MaxValue) { span[0] = 0xd9; span[1] = (byte)byteCount; }
            else if (byteCount <= ushort.MaxValue) { span[0] = 0xda; BinaryPrimitives.WriteUInt16BigEndian(span.Slice(1, 2), (ushort)byteCount); }
            else { span[0] = 0xdb; BinaryPrimitives.WriteUInt32BigEndian(span.Slice(1, 4), (uint)byteCount); }

            writer.Advance(headerSize + byteCount);
            return null;
        }

        private string? WriteArray(JsonElement array, int depth)
        {
            if (depth >= maxDepth) { return "JSON nesting exceeds maximum depth."; }

            int count = array.GetArrayLength();
            if (count <= 15) { WriteByte((byte)(0x90 | count)); }
            else if (count <= ushort.MaxValue) { var s = writer.GetSpan(3); s[0] = 0xdc; BinaryPrimitives.WriteUInt16BigEndian(s.Slice(1, 2), (ushort)count); writer.Advance(3); }
            else { var s = writer.GetSpan(5); s[0] = 0xdd; BinaryPrimitives.WriteUInt32BigEndian(s.Slice(1, 4), (uint)count); writer.Advance(5); }

            int nextDepth = depth + 1;
            foreach (var item in array.EnumerateArray())
            {
                var error = WriteValue(item, nextDepth);
                if (error is not null) { return error; }
            }

            return null;
        }

        private string? WriteObject(JsonElement obj, int depth)
        {
            if (depth >= maxDepth) { return "JSON nesting exceeds maximum depth."; }

            int count = obj.GetPropertyCount();
            if (count <= 15) { WriteByte((byte)(0x80 | count)); }
            else if (count <= ushort.MaxValue) { var s = writer.GetSpan(3); s[0] = 0xde; BinaryPrimitives.WriteUInt16BigEndian(s.Slice(1, 2), (ushort)count); writer.Advance(3); }
            else { var s = writer.GetSpan(5); s[0] = 0xdf; BinaryPrimitives.WriteUInt32BigEndian(s.Slice(1, 4), (uint)count); writer.Advance(5); }

            if (count == 0) { return null; }

            int nextDepth = depth + 1;

            if (count <= InlineKeyLimit)
            {
                Span<int> lengths = stackalloc int[count];
                Span<int> hashes = stackalloc int[count];
                bool anyEscaped = false;
                int index = 0;

                foreach (var prop in obj.EnumerateObject())
                {
                    var rawName = JsonMarshal.GetRawUtf8PropertyName(prop);
                    bool escaped = rawName.IndexOf((byte)'\\') >= 0;
                    if (!escaped && !anyEscaped)
                    {
                        int len = rawName.Length;
                        int hash = HashUtf8Bytes(rawName);
                        for (int j = 0; j < index; j++)
                        {
                            if (lengths[j] == len && hashes[j] == hash && HasDuplicateBefore(obj, index, rawName))
                            {
                                return "Duplicate key in JSON object.";
                            }
                        }

                        lengths[index] = len;
                        hashes[index] = hash;
                        index++;
                        WriteUtf8Span(rawName);
                    }
                    else
                    {
                        anyEscaped = true;
                        string name = prop.Name;
                        if (HasDuplicateStringBefore(obj, index, name))
                        {
                            return "Duplicate key in JSON object.";
                        }

                        index++;
                        var keyError = WriteString(name);
                        if (keyError is not null) { return keyError; }
                    }

                    var valueError = WriteValue(prop.Value, nextDepth);
                    if (valueError is not null) { return valueError; }
                }

                return null;
            }

            var seen = new HashSet<string>(count, StringComparer.Ordinal);
            foreach (var prop in obj.EnumerateObject())
            {
                string name = prop.Name;
                if (!seen.Add(name)) { return "Duplicate key in JSON object."; }

                var rawName = JsonMarshal.GetRawUtf8PropertyName(prop);
                if (rawName.IndexOf((byte)'\\') < 0)
                {
                    WriteUtf8Span(rawName);
                }
                else
                {
                    var keyError = WriteString(name);
                    if (keyError is not null) { return keyError; }
                }

                var valueError = WriteValue(prop.Value, nextDepth);
                if (valueError is not null) { return valueError; }
            }

            return null;
        }

        private static bool HasDuplicateBefore(JsonElement obj, int limit, ReadOnlySpan<byte> target)
        {
            int i = 0;
            foreach (var prop in obj.EnumerateObject())
            {
                if (i >= limit) { break; }
                if (JsonMarshal.GetRawUtf8PropertyName(prop).SequenceEqual(target)) { return true; }
                i++;
            }

            return false;
        }

        private static bool HasDuplicateStringBefore(JsonElement obj, int limit, string target)
        {
            int i = 0;
            foreach (var prop in obj.EnumerateObject())
            {
                if (i >= limit) { break; }
                if (string.Equals(prop.Name, target, StringComparison.Ordinal)) { return true; }
                i++;
            }

            return false;
        }
    }
}

internal sealed class PooledBufferWriter(int initialCapacity) : IBufferWriter<byte>, IDisposable
{
    private byte[] buffer = ArrayPool<byte>.Shared.Rent(initialCapacity);
    private int index;

    public ReadOnlyMemory<byte> WrittenMemory => buffer.AsMemory(0, index);
    public ReadOnlySpan<byte> WrittenSpan => buffer.AsSpan(0, index);

    public void Advance(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (index + count > buffer.Length) { throw new InvalidOperationException("Cannot advance past the end of the buffer."); }
        index += count;
    }

    public Memory<byte> GetMemory(int sizeHint = 0) { EnsureCapacity(sizeHint); return buffer.AsMemory(index); }
    public Span<byte> GetSpan(int sizeHint = 0) { EnsureCapacity(sizeHint); return buffer.AsSpan(index); }

    public void Dispose()
    {
        var toReturn = buffer;
        buffer = [];
        index = 0;
        if (toReturn.Length > 0) { ArrayPool<byte>.Shared.Return(toReturn); }
    }

    private void EnsureCapacity(int sizeHint)
    {
        int required = sizeHint <= 0 ? 1 : sizeHint;
        if (buffer.Length - index >= required) { return; }
        int newSize = Math.Max(buffer.Length + Math.Max(required, buffer.Length), index + required);
        var next = ArrayPool<byte>.Shared.Rent(newSize);
        buffer.AsSpan(0, index).CopyTo(next);
        ArrayPool<byte>.Shared.Return(buffer);
        buffer = next;
    }
}
