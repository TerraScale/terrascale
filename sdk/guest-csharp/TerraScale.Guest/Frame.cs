using System.Buffers;
using System.Buffers.Binary;
using System.Text.Json;

namespace TerraScale.Guest;

public enum FrameFormat : byte
{
    Json = 1,
    MessagePack = 2,
}

public sealed record DecodedFrame(FrameFormat Format, JsonElement Meta, ReadOnlyMemory<byte> Body);
public sealed record FrameError(string Message);
public readonly union FrameDecodeResult(DecodedFrame, FrameError);

public static class AbiFrame
{
    public const int HeaderSize = 8;
    public const int MaxMetaBytes = 1024 * 1024;

    public static byte[] Encode(Action<Utf8JsonWriter> writeMeta, ReadOnlySpan<byte> body = default)
    {
        var buffer = new ArrayBufferWriter<byte>(HeaderSize + 256);
        var header = buffer.GetSpan(HeaderSize);
        header[..HeaderSize].Clear();
        buffer.Advance(HeaderSize);

        using (var writer = new Utf8JsonWriter(buffer))
        {
            writeMeta(writer);
        }

        var metaLen = buffer.WrittenCount - HeaderSize;
        var output = new byte[HeaderSize + metaLen + body.Length];
        buffer.WrittenSpan.CopyTo(output);
        output[0] = (byte)FrameFormat.Json;
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(4, 4), (uint)metaLen);
        if (!body.IsEmpty)
        {
            body.CopyTo(output.AsSpan(HeaderSize + metaLen));
        }

        return output;
    }

    public static byte[] Encode(ReadOnlySpan<byte> metaJson, ReadOnlySpan<byte> body = default)
    {
        var output = new byte[HeaderSize + metaJson.Length + body.Length];
        output[0] = (byte)FrameFormat.Json;
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(4, 4), (uint)metaJson.Length);
        metaJson.CopyTo(output.AsSpan(HeaderSize));
        if (!body.IsEmpty)
        {
            body.CopyTo(output.AsSpan(HeaderSize + metaJson.Length));
        }

        return output;
    }

    public static FrameDecodeResult Decode(ReadOnlyMemory<byte> raw)
    {
        var span = raw.Span;
        if (span.Length < HeaderSize)
        {
            return new FrameError("Frame is shorter than 8 bytes.");
        }

        var format = span[0] switch
        {
            (byte)FrameFormat.Json => FrameFormat.Json,
            (byte)FrameFormat.MessagePack => FrameFormat.MessagePack,
            _ => (FrameFormat)0,
        };

        if (format != FrameFormat.Json)
        {
            return new FrameError(format == FrameFormat.MessagePack
                ? "MessagePack frames are not supported by this guest SDK; set wire to json."
                : "Unsupported frame format byte.");
        }

        if ((span[1] | span[2] | span[3]) != 0)
        {
            return new FrameError("Reserved frame header bytes must be zero.");
        }

        var metaLen = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(4, 4));
        if (metaLen == 0 || metaLen > MaxMetaBytes)
        {
            return new FrameError("Frame metadata length is out of range.");
        }

        if (metaLen > (uint)(span.Length - HeaderSize))
        {
            return new FrameError("Frame metadata length exceeds total frame size.");
        }

        var metaSlice = raw.Slice(HeaderSize, (int)metaLen);
        var bodySlice = raw.Slice(HeaderSize + (int)metaLen);

        try
        {
            using var doc = JsonDocument.Parse(metaSlice, GuestJson.DocumentOptions);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new FrameError("Frame metadata must be a JSON object.");
            }

            return new DecodedFrame(format, doc.RootElement.Clone(), bodySlice);
        }
        catch (JsonException)
        {
            return new FrameError("Frame metadata is not valid JSON.");
        }
    }
}
