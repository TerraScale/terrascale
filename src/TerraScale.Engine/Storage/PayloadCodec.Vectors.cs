using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text.Json;
using ZstdSharp;

namespace TerraScale.Engine.Storage;

public static partial class PayloadCodec
{
    public const int VectorHeaderBytes = 9;
    public const int MinVectorLength = 8;
    private const int MinVectorZstdLength = 32;
    private const int MaxVectorElements = 65536;
    private const byte TagVectorBinary = 0x01;
    private const byte TagVectorZstd = 0x02;
    private const byte VectorElemFloat32 = 1;
    private const byte VectorElemFloat64 = 2;

    public static bool IsBinaryVector(ReadOnlySpan<byte> data) =>
        data.Length >= VectorHeaderBytes
        && (data[0] == TagVectorBinary || (data[0] == TagVectorZstd && data.Length > VectorHeaderBytes))
        && data[1] == (byte)'T'
        && data[2] == (byte)'S'
        && data[3] == (byte)'V'
        && (data[4] == VectorElemFloat32 || data[4] == VectorElemFloat64);

    public static bool TryEncodeVectorJson(ReadOnlySpan<byte> utf8Json, out byte[] encoded)
    {
        encoded = [];
        var trimmed = TrimJsonWhitespace(utf8Json);
        if (trimmed.Length < 16 || trimmed[0] != (byte)'[' || trimmed[^1] != (byte)']')
        {
            return false;
        }

        var doubles = new List<double>(64);
        var allFloat32Exact = true;
        try
        {
            var reader = new Utf8JsonReader(trimmed, isFinalBlock: true, state: default);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
            {
                return false;
            }

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndArray)
                {
                    break;
                }

                if (reader.TokenType != JsonTokenType.Number)
                {
                    return false;
                }

                if (reader.TryGetInt64(out var i64))
                {
                    if (i64 == long.MinValue || Math.Abs(i64) > (1L << 53))
                    {
                        return false;
                    }
                }
                else if (reader.ValueSpan.IndexOfAny(".eE"u8) < 0)
                {
                    return false;
                }

                if (!reader.TryGetDouble(out var value) || !double.IsFinite(value))
                {
                    return false;
                }

                if (allFloat32Exact)
                {
                    var single = (float)value;
                    if (!float.IsFinite(single) || (double)single != value)
                    {
                        allFloat32Exact = false;
                    }
                }

                doubles.Add(value);
            }

            if (doubles.Count < MinVectorLength || doubles.Count > MaxVectorElements || reader.Read())
            {
                return false;
            }
        }
        catch (JsonException)
        {
            return false;
        }

        var count = doubles.Count;
        var elemSize = allFloat32Exact ? sizeof(float) : sizeof(double);
        var elemType = allFloat32Exact ? VectorElemFloat32 : VectorElemFloat64;
        var rawLen = count * elemSize;
        var tsv1Len = VectorHeaderBytes + rawLen;
        if (count < MinVectorZstdLength)
        {
            if (tsv1Len >= utf8Json.Length)
            {
                return false;
            }

            encoded = new byte[tsv1Len];
            WriteVectorHeader(encoded, TagVectorBinary, elemType, count);
            WriteRawVectorValues(doubles, allFloat32Exact, encoded.AsSpan(VectorHeaderBytes));
            return true;
        }

        var rawRented = ArrayPool<byte>.Shared.Rent(rawLen);
        var shuffledRented = ArrayPool<byte>.Shared.Rent(rawLen);
        byte[]? compressedRented = null;
        try
        {
            var rawSpan = rawRented.AsSpan(0, rawLen);
            var shuffledSpan = shuffledRented.AsSpan(0, rawLen);
            WriteRawVectorValues(doubles, allFloat32Exact, rawSpan);
            ByteShuffle(rawSpan, shuffledSpan, elemSize, count);

            var maxCompressed = Compressor.GetCompressBound(rawLen);
            compressedRented = ArrayPool<byte>.Shared.Rent(VectorHeaderBytes + maxCompressed);
            var state = RentCodecState();
            try
            {
                var written = state.VectorCompressor.Wrap(shuffledSpan, compressedRented.AsSpan(VectorHeaderBytes, maxCompressed));
                var tsv2Len = VectorHeaderBytes + written;
                if (tsv2Len < tsv1Len && tsv2Len < utf8Json.Length)
                {
                    WriteVectorHeader(compressedRented, TagVectorZstd, elemType, count);
                    encoded = new byte[tsv2Len];
                    Buffer.BlockCopy(compressedRented, 0, encoded, 0, tsv2Len);
                    return true;
                }
            }
            catch (ZstdException)
            {
            }
            finally
            {
                ReturnCodecState(state);
            }

            if (tsv1Len >= utf8Json.Length)
            {
                return false;
            }

            encoded = new byte[tsv1Len];
            WriteVectorHeader(encoded, TagVectorBinary, elemType, count);
            rawSpan.CopyTo(encoded.AsSpan(VectorHeaderBytes));
            return true;
        }
        finally
        {
            if (compressedRented is not null)
            {
                ArrayPool<byte>.Shared.Return(compressedRented);
            }

            ArrayPool<byte>.Shared.Return(shuffledRented);
            ArrayPool<byte>.Shared.Return(rawRented);
        }
    }

    public static bool TryDecodeVectorFloats(ReadOnlySpan<byte> data, out float[] vector)
    {
        vector = [];
        if (!TryReadVectorRawBytes(data, out var elemType, out var count, out var payload, out var rentedOwner))
        {
            return false;
        }

        try
        {
            var result = new float[count];
            if (elemType == VectorElemFloat32)
            {
                if (BitConverter.IsLittleEndian)
                {
                    MemoryMarshal.Cast<byte, float>(payload).CopyTo(result);
                }
                else
                {
                    for (var i = 0; i < count; i++)
                    {
                        result[i] = BinaryPrimitives.ReadSingleLittleEndian(payload.Slice(i * sizeof(float), sizeof(float)));
                    }
                }
            }
            else
            {
                for (var i = 0; i < count; i++)
                {
                    result[i] = (float)BinaryPrimitives.ReadDoubleLittleEndian(payload.Slice(i * sizeof(double), sizeof(double)));
                }
            }

            vector = result;
            return true;
        }
        finally
        {
            if (rentedOwner is not null)
            {
                ArrayPool<byte>.Shared.Return(rentedOwner);
            }
        }
    }

    public static bool TryDecodeVectorDoubles(ReadOnlySpan<byte> data, out double[] vector)
    {
        vector = [];
        if (!TryReadVectorRawBytes(data, out var elemType, out var count, out var payload, out var rentedOwner))
        {
            return false;
        }

        try
        {
            var result = new double[count];
            if (elemType == VectorElemFloat32)
            {
                for (var i = 0; i < count; i++)
                {
                    result[i] = BinaryPrimitives.ReadSingleLittleEndian(payload.Slice(i * sizeof(float), sizeof(float)));
                }
            }
            else if (BitConverter.IsLittleEndian)
            {
                MemoryMarshal.Cast<byte, double>(payload).CopyTo(result);
            }
            else
            {
                for (var i = 0; i < count; i++)
                {
                    result[i] = BinaryPrimitives.ReadDoubleLittleEndian(payload.Slice(i * sizeof(double), sizeof(double)));
                }
            }

            vector = result;
            return true;
        }
        finally
        {
            if (rentedOwner is not null)
            {
                ArrayPool<byte>.Shared.Return(rentedOwner);
            }
        }
    }

    private static bool TryWriteBinaryVectorJson(ReadOnlySpan<byte> data, ArrayBufferWriter<byte> writer)
    {
        if (!TryReadVectorRawBytes(data, out var elemType, out var count, out var payload, out var rentedOwner))
        {
            return false;
        }

        try
        {
            using var json = new Utf8JsonWriter(writer);
            json.WriteStartArray();
            if (elemType == VectorElemFloat32)
            {
                for (var i = 0; i < count; i++)
                {
                    json.WriteNumberValue((double)BinaryPrimitives.ReadSingleLittleEndian(payload.Slice(i * sizeof(float), sizeof(float))));
                }
            }
            else
            {
                for (var i = 0; i < count; i++)
                {
                    json.WriteNumberValue(BinaryPrimitives.ReadDoubleLittleEndian(payload.Slice(i * sizeof(double), sizeof(double))));
                }
            }

            json.WriteEndArray();
            json.Flush();
            return true;
        }
        finally
        {
            if (rentedOwner is not null)
            {
                ArrayPool<byte>.Shared.Return(rentedOwner);
            }
        }
    }

    private static bool TryReadVectorRawBytes(
        ReadOnlySpan<byte> data,
        out byte elemType,
        out int count,
        out ReadOnlySpan<byte> rawPayload,
        out byte[]? rentedOwner)
    {
        elemType = 0;
        count = 0;
        rawPayload = default;
        rentedOwner = null;
        if (!IsBinaryVector(data))
        {
            return false;
        }

        elemType = data[4];
        count = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(5, 4));
        if (count <= 0 || count > MaxVectorElements)
        {
            return false;
        }

        var elemSize = elemType == VectorElemFloat32 ? sizeof(float) : sizeof(double);
        var rawLen = count * elemSize;
        if (data[0] == TagVectorBinary)
        {
            if (data.Length != VectorHeaderBytes + rawLen)
            {
                return false;
            }

            rawPayload = data.Slice(VectorHeaderBytes);
            return true;
        }

        var shuffled = ArrayPool<byte>.Shared.Rent(rawLen);
        byte[]? unshuffled = null;
        var state = RentCodecState();
        try
        {
            var written = state.PlainDecompressor.Unwrap(data.Slice(VectorHeaderBytes), shuffled.AsSpan(0, rawLen));
            if (written != rawLen)
            {
                return false;
            }

            unshuffled = ArrayPool<byte>.Shared.Rent(rawLen);
            ByteUnshuffle(shuffled.AsSpan(0, rawLen), unshuffled.AsSpan(0, rawLen), elemSize, count);
            rentedOwner = unshuffled;
            rawPayload = unshuffled.AsSpan(0, rawLen);
            unshuffled = null;
            return true;
        }
        catch (ZstdException)
        {
            return false;
        }
        finally
        {
            ReturnCodecState(state);
            if (unshuffled is not null)
            {
                ArrayPool<byte>.Shared.Return(unshuffled);
            }

            ArrayPool<byte>.Shared.Return(shuffled);
        }
    }

    private static void WriteVectorHeader(Span<byte> dest, byte tag, byte elemType, int count)
    {
        dest[0] = tag;
        dest[1] = (byte)'T';
        dest[2] = (byte)'S';
        dest[3] = (byte)'V';
        dest[4] = elemType;
        BinaryPrimitives.WriteInt32LittleEndian(dest.Slice(5, 4), count);
    }

    private static void WriteRawVectorValues(List<double> doubles, bool asFloat32, Span<byte> dest)
    {
        if (asFloat32)
        {
            for (var i = 0; i < doubles.Count; i++)
            {
                BinaryPrimitives.WriteSingleLittleEndian(dest.Slice(i * sizeof(float), sizeof(float)), (float)doubles[i]);
            }
        }
        else
        {
            for (var i = 0; i < doubles.Count; i++)
            {
                BinaryPrimitives.WriteDoubleLittleEndian(dest.Slice(i * sizeof(double), sizeof(double)), doubles[i]);
            }
        }
    }

    private static void ByteShuffle(ReadOnlySpan<byte> src, Span<byte> dst, int elemSize, int count)
    {
        if (elemSize == sizeof(float))
        {
            var p1 = count;
            var p2 = count * 2;
            var p3 = count * 3;
            for (var i = 0; i < count; i++)
            {
                var s = i * 4;
                dst[i] = src[s];
                dst[p1 + i] = src[s + 1];
                dst[p2 + i] = src[s + 2];
                dst[p3 + i] = src[s + 3];
            }

            return;
        }

        var d1 = count;
        var d2 = count * 2;
        var d3 = count * 3;
        var d4 = count * 4;
        var d5 = count * 5;
        var d6 = count * 6;
        var d7 = count * 7;
        for (var i = 0; i < count; i++)
        {
            var s = i * 8;
            dst[i] = src[s];
            dst[d1 + i] = src[s + 1];
            dst[d2 + i] = src[s + 2];
            dst[d3 + i] = src[s + 3];
            dst[d4 + i] = src[s + 4];
            dst[d5 + i] = src[s + 5];
            dst[d6 + i] = src[s + 6];
            dst[d7 + i] = src[s + 7];
        }
    }

    private static void ByteUnshuffle(ReadOnlySpan<byte> src, Span<byte> dst, int elemSize, int count)
    {
        if (elemSize == sizeof(float))
        {
            var p1 = count;
            var p2 = count * 2;
            var p3 = count * 3;
            for (var i = 0; i < count; i++)
            {
                var d = i * 4;
                dst[d] = src[i];
                dst[d + 1] = src[p1 + i];
                dst[d + 2] = src[p2 + i];
                dst[d + 3] = src[p3 + i];
            }

            return;
        }

        var s1 = count;
        var s2 = count * 2;
        var s3 = count * 3;
        var s4 = count * 4;
        var s5 = count * 5;
        var s6 = count * 6;
        var s7 = count * 7;
        for (var i = 0; i < count; i++)
        {
            var d = i * 8;
            dst[d] = src[i];
            dst[d + 1] = src[s1 + i];
            dst[d + 2] = src[s2 + i];
            dst[d + 3] = src[s3 + i];
            dst[d + 4] = src[s4 + i];
            dst[d + 5] = src[s5 + i];
            dst[d + 6] = src[s6 + i];
            dst[d + 7] = src[s7 + i];
        }
    }

    private static ReadOnlySpan<byte> TrimJsonWhitespace(ReadOnlySpan<byte> span)
    {
        var start = 0;
        var end = span.Length - 1;
        while (start <= end && span[start] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
        {
            start++;
        }

        while (end >= start && span[end] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
        {
            end--;
        }

        return start > end ? default : span.Slice(start, end - start + 1);
    }
}
