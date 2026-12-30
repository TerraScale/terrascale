using System.Buffers.Binary;
using System.Text.Json;

namespace TerraScale.Hosting;

public static class AbiFrame
{
    public const int HeaderSize = 8;
    public const int MaxDepth = 40;

    private static readonly JsonDocumentOptions JsonOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = MaxDepth,
    };

    private static readonly JsonWriterOptions JsonWriterOptions = new()
    {
        Indented = false,
        SkipValidation = false,
    };

    public static AbiReadResult Read(ReadOnlyMemory<byte> frame)
    {
        var span = frame.Span;
        if (span.Length < HeaderSize)
        {
            return new AbiMalformed("Frame is shorter than 8 bytes.");
        }

        AbiFormat format = span[0] switch
        {
            (byte)AbiFormat.Json => AbiFormat.Json,
            (byte)AbiFormat.MessagePack => AbiFormat.MessagePack,
            _ => 0,
        };

        if (format == 0)
        {
            return new AbiMalformed("Unsupported frame format.");
        }

        if ((span[1] | span[2] | span[3]) != 0)
        {
            return new AbiMalformed("Reserved header bytes must be zero.");
        }

        uint rawMetaLength = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(4, 4));
        if (rawMetaLength == 0)
        {
            return new AbiMalformed("Frame meta must not be empty.");
        }

        if (rawMetaLength > AppPlatformLimits.MaxMetaBytes)
        {
            return new AbiMalformed("Frame meta exceeds the 1 MiB limit.");
        }

        int metaLength = (int)rawMetaLength;
        if (metaLength > span.Length - HeaderSize)
        {
            return new AbiMalformed("Frame meta length exceeds frame length.");
        }

        var metaMemory = frame.Slice(HeaderSize, metaLength);
        var body = frame.Slice(HeaderSize + metaLength);

        return format switch
        {
            AbiFormat.Json => ReadJson(metaMemory, body),
            AbiFormat.MessagePack => ReadMessagePack(metaMemory.Span, body),
            _ => new AbiMalformed("Unsupported frame format."),
        };
    }

    internal static byte[] WriteJsonAnswer(ReadOnlySpan<byte> result)
    {
        ReadOnlySpan<byte> prefix = "{\"ok\":true,\"result\":"u8;
        if (result.Length > AppPlatformLimits.MaxMetaBytes - prefix.Length - 1)
        {
            throw new HostResponseTooLargeException();
        }

        var reader = new Utf8JsonReader(result, new JsonReaderOptions { MaxDepth = MaxDepth - 1 });
        try
        {
            reader.Read();
            reader.Skip();
            reader.Read();
        }
        catch (JsonException)
        {
            throw new HostResponseTooLargeException();
        }

        var length = prefix.Length + result.Length + 1;
        var frame = new byte[HeaderSize + length];
        frame[0] = (byte)AbiFormat.Json;
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(4), (uint)length);
        prefix.CopyTo(frame.AsSpan(HeaderSize));
        result.CopyTo(frame.AsSpan(HeaderSize + prefix.Length));
        frame[^1] = (byte)'}';
        return frame;
    }

    public static byte[] Write(AbiFormat format, JsonElement meta, ReadOnlyMemory<byte> body = default)
    {
        if (format is not (AbiFormat.Json or AbiFormat.MessagePack))
        {
            throw new ArgumentOutOfRangeException(nameof(format));
        }

        if (meta.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("Frame meta must be a JSON object.", nameof(meta));
        }

        if (ExceededDepth(meta, 0))
        {
            throw new ArgumentException("Frame meta exceeds the maximum nesting depth.", nameof(meta));
        }

        using var buffer = new PooledBufferWriter(HeaderSize + 256);
        buffer.GetSpan(HeaderSize).Slice(0, HeaderSize).Clear();
        buffer.Advance(HeaderSize);

        switch (format)
        {
            case AbiFormat.Json:
                using (var writer = new Utf8JsonWriter(buffer, JsonWriterOptions))
                {
                    meta.WriteTo(writer);
                }
                break;

            case AbiFormat.MessagePack:
                var encoded = AbiMessagePack.Encode(meta, buffer, MaxDepth);
                switch (encoded)
                {
                    case AbiOk:
                        break;
                    case AbiMalformed malformed:
                        throw new ArgumentException(malformed.Reason, nameof(meta));
                }
                break;
        }

        int metaLength = buffer.WrittenSpan.Length - HeaderSize;
        if (metaLength > AppPlatformLimits.MaxMetaBytes)
        {
            throw new ArgumentException("Frame meta exceeds the 1 MiB limit.", nameof(meta));
        }

        var output = new byte[HeaderSize + metaLength + body.Length];
        buffer.WrittenSpan.CopyTo(output);
        output[0] = (byte)format;
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(4, 4), (uint)metaLength);
        if (!body.IsEmpty)
        {
            body.Span.CopyTo(output.AsSpan(HeaderSize + metaLength));
        }

        return output;
    }

    private static AbiReadResult ReadJson(ReadOnlyMemory<byte> metaMemory, ReadOnlyMemory<byte> body)
    {
        try
        {
            using var document = JsonDocument.Parse(metaMemory, JsonOptions);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new AbiMalformed("Frame meta must be a map.");
            }

            return new AbiMessage(AbiFormat.Json, document.RootElement.Clone(), body);
        }
        catch (JsonException)
        {
            return new AbiMalformed("Frame meta is not valid JSON.");
        }
    }

    private static AbiReadResult ReadMessagePack(ReadOnlySpan<byte> metaSpan, ReadOnlyMemory<byte> body)
    {
        using var jsonBuffer = new PooledBufferWriter(Math.Min(Math.Max(metaSpan.Length * 2, 128), AppPlatformLimits.MaxMetaBytes * 4));
        using (var writer = new Utf8JsonWriter(jsonBuffer, JsonWriterOptions))
        {
            var decoded = AbiMessagePack.DecodeObjectToJson(metaSpan, writer, MaxDepth);
            switch (decoded)
            {
                case AbiOk:
                    break;
                case AbiMalformed malformed:
                    return malformed;
            }
        }

        try
        {
            using var document = JsonDocument.Parse(jsonBuffer.WrittenMemory, JsonOptions);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new AbiMalformed("Frame meta must be a map.");
            }

            return new AbiMessage(AbiFormat.MessagePack, document.RootElement.Clone(), body);
        }
        catch (JsonException)
        {
            return new AbiMalformed("Decoded MessagePack meta is not valid JSON.");
        }
    }

    private static bool ExceededDepth(JsonElement element, int depth)
    {
        if (element.ValueKind is JsonValueKind.Object)
        {
            if (depth >= MaxDepth)
            {
                return true;
            }

            int next = depth + 1;
            foreach (var prop in element.EnumerateObject())
            {
                if (ExceededDepth(prop.Value, next))
                {
                    return true;
                }
            }
        }
        else if (element.ValueKind is JsonValueKind.Array)
        {
            if (depth >= MaxDepth)
            {
                return true;
            }

            int next = depth + 1;
            foreach (var item in element.EnumerateArray())
            {
                if (ExceededDepth(item, next))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
