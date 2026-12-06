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
    private const int StackTextBytes = 512;

    private const byte RowTag = (byte)'r';
    private const byte DigestTag = (byte)'q';
    private const byte AggregateTag = (byte)'g';
    private const byte SpecTag = (byte)'k';
    private const byte ObjectTag = (byte)'o';
    private const byte ArrayTag = (byte)'a';
    private const byte StringTag = (byte)'s';
    private const byte NumberTag = (byte)'n';
    private const byte TrueTag = (byte)'t';
    private const byte FalseTag = (byte)'f';
    private const byte NullTag = (byte)'z';
    private const byte UndefinedTag = (byte)'u';
    private const byte AbsentTag = 0;
    private const byte PresentTag = 1;

    public static LiveRowSnapshot ToLiveRow(StoredDocument doc) =>
        new(doc.Id, RowHash(doc), doc.CreatedAt, doc.UpdatedAt, doc.Data);

    public static string RowHash(StoredDocument doc)
    {
        using var hasher = new CanonicalHasher();
        hasher.Tag(RowTag);
        hasher.Text(doc.Id);
        hasher.Int64(doc.CreatedAt.UtcTicks);
        hasher.Int64(doc.UpdatedAt.UtcTicks);
        AppendFields(hasher, doc.Data);
        return ShortHash(hasher);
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

        return ShortHash(hasher);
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

        return ShortHash(hasher);
    }

    public static string QuerySpecKey(LiveQuerySpec spec)
    {
        var element = JsonSerializer.SerializeToElement(spec, EngineJson.Options);
        using var hasher = new CanonicalHasher();
        hasher.Tag(SpecTag);
        AppendElement(hasher, element);
        return Base64Url.EncodeToString(hasher.Finish());
    }

    private static string ShortHash(CanonicalHasher hasher) =>
        Base64Url.EncodeToString(hasher.Finish().AsSpan(0, ShortHashBytes));

    private static void AppendFields(CanonicalHasher hasher, IReadOnlyDictionary<string, JsonElement> fields)
    {
        hasher.Tag(ObjectTag);
        hasher.Int64(fields.Count);
        var keys = new string[fields.Count];
        var index = 0;
        foreach (var key in fields.Keys)
        {
            keys[index++] = key;
        }

        Array.Sort(keys, StringComparer.Ordinal);
        for (var i = 0; i < keys.Length; i++)
        {
            hasher.Text(keys[i]);
            AppendElement(hasher, fields[keys[i]]);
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
        foreach (var property in properties.OrderBy(static p => p.Name, StringComparer.Ordinal))
        {
            hasher.Text(property.Name);
            AppendElement(hasher, property.Value);
        }
    }

    private sealed class CanonicalHasher : IDisposable
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        public void Tag(byte tag)
        {
            Span<byte> buffer = stackalloc byte[1];
            buffer[0] = tag;
            _hash.AppendData(buffer);
        }

        public void Int64(long value)
        {
            Span<byte> buffer = stackalloc byte[sizeof(long)];
            BinaryPrimitives.WriteInt64LittleEndian(buffer, value);
            _hash.AppendData(buffer);
        }

        public void Text(string? value)
        {
            if (value is null)
            {
                Tag(AbsentTag);
                return;
            }

            Tag(PresentTag);
            var max = Encoding.UTF8.GetMaxByteCount(value.Length);
            if (max <= StackTextBytes)
            {
                Span<byte> buffer = stackalloc byte[StackTextBytes];
                AppendText(value, buffer);
                return;
            }

            var rented = ArrayPool<byte>.Shared.Rent(max);
            try
            {
                AppendText(value, rented);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        public byte[] Finish() => _hash.GetHashAndReset();

        public void Dispose() => _hash.Dispose();

        private void AppendText(string value, Span<byte> buffer)
        {
            var written = Encoding.UTF8.GetBytes(value, buffer);
            Int64(written);
            _hash.AppendData(buffer[..written]);
        }
    }
}
