using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Engine.Query;

namespace TerraScale.Engine.Live;

public static class LiveCanonical
{
    private const int ShortHashBytes = 8;
    private const int InitialBufferCapacity = 1024;
    private const int MaxRetainedBufferCapacity = 65536;

    internal const byte RowTag = (byte)'r';
    private const byte DigestTag = (byte)'q';
    private const byte AggregateTag = (byte)'g';
    private const byte SpecTag = (byte)'k';
    internal const byte ObjectTag = (byte)'o';
    internal const byte ArrayTag = (byte)'a';
    internal const byte StringTag = (byte)'s';
    internal const byte NumberTag = (byte)'n';
    internal const byte TrueTag = (byte)'t';
    internal const byte FalseTag = (byte)'f';
    internal const byte NullTag = (byte)'z';
    private const byte UndefinedTag = (byte)'u';
    private const byte AbsentTag = 0;
    internal const byte PresentTag = 1;

    [ThreadStatic]
    private static ArrayBufferWriter<byte>? _hashBuffer;

    public static LiveRowSnapshot ToLiveRow(StoredDocument doc) => LiveRowHasher.Hash(doc) switch
    {
        LiveRowDigest digest => new(doc.Id, digest.Hash, doc.CreatedAt, doc.UpdatedAt, doc.Data) { DataBytes = digest.DataBytes },
        LiveRowUndecided => new(doc.Id, HashFields(doc), doc.CreatedAt, doc.UpdatedAt, doc.Data),
    };

    public static string RowHash(StoredDocument doc) => LiveRowHasher.Hash(doc) switch
    {
        LiveRowDigest digest => digest.Hash,
        LiveRowUndecided => HashFields(doc),
    };

    internal static string ShortHash(ReadOnlySpan<byte> canonical)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(canonical, hash);
        return Base64Url.EncodeToString(hash[..ShortHashBytes]);
    }

    internal static string HashFields(StoredDocument doc)
    {
        using var hasher = new CanonicalHasher();
        hasher.Tag(RowTag);
        hasher.Text(doc.Id);
        hasher.Int64(doc.CreatedAt.UtcTicks);
        hasher.Int64(doc.UpdatedAt.UtcTicks);
        AppendFields(hasher, doc.Data);
        return hasher.FinishShort();
    }

    public static string QueryDigest(long? total, IReadOnlyList<LiveRowSnapshot> rows)
    {
        using var hasher = new CanonicalHasher();
        hasher.Tag(DigestTag);
        if (total is { } count)
        {
            hasher.Tag(PresentTag);
            hasher.Int64(count);
        }
        else
        {
            hasher.Tag(AbsentTag);
        }

        hasher.Int64(rows.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            hasher.Text(rows[i].Id);
            hasher.Text(rows[i].Hash);
        }

        return hasher.FinishShort();
    }

    public static string AggregateDigest(IReadOnlyList<IReadOnlyDictionary<string, JsonElement>> rows)
    {
        using var hasher = new CanonicalHasher();
        hasher.Tag(AggregateTag);
        hasher.Int64(rows.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            AppendFields(hasher, rows[i]);
        }

        return hasher.FinishShort();
    }

    public static string QuerySpecKey(LiveQuerySpec spec)
    {
        var element = JsonSerializer.SerializeToElement(spec, EngineJson.Options);
        using var hasher = new CanonicalHasher();
        hasher.Tag(SpecTag);
        AppendElement(hasher, element);
        return hasher.FinishFull();
    }

    private static void AppendFields(CanonicalHasher hasher, IReadOnlyDictionary<string, JsonElement> fields)
    {
        hasher.Tag(ObjectTag);
        var count = fields.Count;
        hasher.Int64(count);
        if (count == 0)
        {
            return;
        }

        var keys = ArrayPool<string>.Shared.Rent(count);
        try
        {
            var index = 0;
            foreach (var key in fields.Keys)
            {
                keys[index++] = key;
            }

            Array.Sort(keys, 0, count, StringComparer.Ordinal);
            for (var i = 0; i < count; i++)
            {
                hasher.Text(keys[i]);
                AppendElement(hasher, fields[keys[i]]);
            }
        }
        finally
        {
            Array.Clear(keys, 0, count);
            ArrayPool<string>.Shared.Return(keys);
        }
    }

    private static void AppendElement(CanonicalHasher hasher, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                AppendObject(hasher, element);
                break;
            case JsonValueKind.Array:
                hasher.Tag(ArrayTag);
                hasher.Int64(element.GetArrayLength());
                foreach (var item in element.EnumerateArray())
                {
                    AppendElement(hasher, item);
                }

                break;
            case JsonValueKind.String:
                hasher.Tag(StringTag);
                hasher.Text(element.GetString());
                break;
            case JsonValueKind.Number:
                hasher.Tag(NumberTag);
                hasher.Text(element.GetRawText());
                break;
            case JsonValueKind.True:
                hasher.Tag(TrueTag);
                break;
            case JsonValueKind.False:
                hasher.Tag(FalseTag);
                break;
            case JsonValueKind.Null:
                hasher.Tag(NullTag);
                break;
            case JsonValueKind.Undefined:
                hasher.Tag(UndefinedTag);
                break;
        }
    }

    private static void AppendObject(CanonicalHasher hasher, JsonElement element)
    {
        var properties = new List<JsonProperty>();
        foreach (var property in element.EnumerateObject())
        {
            properties.Add(property);
        }

        hasher.Tag(ObjectTag);
        hasher.Int64(properties.Count);
        properties.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
        for (var i = 0; i < properties.Count; i++)
        {
            var property = properties[i];
            hasher.Text(property.Name);
            AppendElement(hasher, property.Value);
        }
    }

    private ref struct CanonicalHasher
    {
        private ArrayBufferWriter<byte>? _buffer;

        public CanonicalHasher()
        {
            var buffer = _hashBuffer;
            if (buffer is not null)
            {
                _hashBuffer = null;
                buffer.ResetWrittenCount();
                _buffer = buffer;
            }
            else
            {
                _buffer = new ArrayBufferWriter<byte>(InitialBufferCapacity);
            }
        }

        public void Tag(byte tag)
        {
            var span = _buffer!.GetSpan(1);
            span[0] = tag;
            _buffer.Advance(1);
        }

        public void Int64(long value)
        {
            var span = _buffer!.GetSpan(sizeof(long));
            BinaryPrimitives.WriteInt64LittleEndian(span, value);
            _buffer.Advance(sizeof(long));
        }

        public void Text(string? value)
        {
            if (value is null)
            {
                Tag(AbsentTag);
                return;
            }

            var maxBytes = Encoding.UTF8.GetMaxByteCount(value.Length);
            var span = _buffer!.GetSpan(1 + sizeof(long) + maxBytes);
            span[0] = PresentTag;
            var written = Encoding.UTF8.GetBytes(value, span[(1 + sizeof(long))..]);
            BinaryPrimitives.WriteInt64LittleEndian(span.Slice(1, sizeof(long)), written);
            _buffer.Advance(1 + sizeof(long) + written);
        }

        public string FinishShort() => ShortHash(_buffer!.WrittenSpan);

        public string FinishFull()
        {
            Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
            SHA256.HashData(_buffer!.WrittenSpan, hash);
            return Base64Url.EncodeToString(hash);
        }

        public void Dispose()
        {
            if (_buffer is { } buffer)
            {
                _buffer = null;
                if (buffer.Capacity <= MaxRetainedBufferCapacity)
                {
                    buffer.ResetWrittenCount();
                    _hashBuffer = buffer;
                }
            }
        }
    }
}
