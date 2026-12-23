using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Engine.Query;

namespace TerraScale.Engine.Live;

internal readonly record struct LiveRowDigest(string Hash, int DataBytes);

internal readonly record struct LiveRowUndecided;

internal readonly union LiveRowDigestOutcome(LiveRowDigest, LiveRowUndecided);

internal sealed class LiveRowHasher : IComparer<LiveRowHasher.Member>
{
    internal const int FieldOverheadBytes = 4;

    private const int TextHeaderBytes = 1 + sizeof(long);
    private const int InitialCapacity = 4096;
    private const int MaxRetainedCapacity = 262_144;
    private const byte FourByteLead = 0xF0;
    private const byte PrivateUseLead = 0xEE;

    [ThreadStatic]
    private static LiveRowHasher? _spare;

    private readonly List<Member> _members = [];
    private byte[] _buffer = new byte[InitialCapacity];
    private byte[] _scratch = [];
    private int _length;
    private int _dataBytes;

    internal readonly record struct Member(int Start, int Length, int NameLength);

    public static LiveRowDigestOutcome Hash(StoredDocument doc)
    {
        if (doc.Data is not RawJsonDocumentData data)
        {
            return new LiveRowUndecided();
        }

        var hasher = _spare ?? new LiveRowHasher();
        _spare = null;
        try
        {
            return hasher.Digest(doc, data.Utf8Json);
        }
        finally
        {
            if (hasher._buffer.Length <= MaxRetainedCapacity && hasher._scratch.Length <= MaxRetainedCapacity)
            {
                _spare = hasher;
            }
        }
    }

    private LiveRowDigestOutcome Digest(StoredDocument doc, ReadOnlySpan<byte> json)
    {
        _length = 0;
        _dataBytes = 0;
        _members.Clear();
        Tag(LiveCanonical.RowTag);
        Text(doc.Id);
        Int64(doc.CreatedAt.UtcTicks);
        Int64(doc.UpdatedAt.UtcTicks);
        var reader = new Utf8JsonReader(json);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject || !Object(ref reader, root: true))
        {
            return new LiveRowUndecided();
        }

        return new LiveRowDigest(LiveCanonical.ShortHash(_buffer.AsSpan(0, _length)), _dataBytes);
    }

    private bool Object(ref Utf8JsonReader reader, bool root = false)
    {
        Tag(LiveCanonical.ObjectTag);
        var countAt = _length;
        Int64(0);
        var first = _members.Count;
        var sorted = true;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var start = _length;
            Text(ref reader);
            var nameLength = _length - start - TextHeaderBytes;
            reader.Read();
            var valueAt = reader.TokenStartIndex;
            if (!Value(ref reader))
            {
                return false;
            }

            if (root)
            {
                _dataBytes += FieldOverheadBytes
                    + Encoding.UTF8.GetCharCount(_buffer.AsSpan(start + TextHeaderBytes, nameLength))
                    + (int)(reader.BytesConsumed - valueAt);
            }

            var member = new Member(start, _length - start, nameLength);
            if (sorted && _members.Count > first)
            {
                sorted = Compare(_members[^1], member) < 0;
            }

            _members.Add(member);
        }

        if (!sorted && !Arrange(first))
        {
            return false;
        }

        BinaryPrimitives.WriteInt64LittleEndian(_buffer.AsSpan(countAt), _members.Count - first);
        _members.RemoveRange(first, _members.Count - first);
        return true;
    }

    private bool Arrange(int first)
    {
        var members = CollectionsMarshal.AsSpan(_members)[first..];
        var bodyAt = members[0].Start;
        var body = _length - bodyAt;
        if (_scratch.Length < body)
        {
            _scratch = new byte[Math.Max(body, InitialCapacity)];
        }

        members.Sort(this);
        var written = 0;
        for (var i = 0; i < members.Length; i++)
        {
            if (i > 0 && Compare(members[i - 1], members[i]) == 0)
            {
                return false;
            }

            _buffer.AsSpan(members[i].Start, members[i].Length).CopyTo(_scratch.AsSpan(written));
            written += members[i].Length;
        }

        _scratch.AsSpan(0, body).CopyTo(_buffer.AsSpan(bodyAt));
        return true;
    }

    private bool Array(ref Utf8JsonReader reader)
    {
        Tag(LiveCanonical.ArrayTag);
        var countAt = _length;
        Int64(0);
        long count = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (!Value(ref reader))
            {
                return false;
            }

            count++;
        }

        BinaryPrimitives.WriteInt64LittleEndian(_buffer.AsSpan(countAt), count);
        return true;
    }

    private bool Value(ref Utf8JsonReader reader)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.StartObject:
                return Object(ref reader);
            case JsonTokenType.StartArray:
                return Array(ref reader);
            case JsonTokenType.String:
                Tag(LiveCanonical.StringTag);
                Text(ref reader);
                return true;
            case JsonTokenType.Number:
                Tag(LiveCanonical.NumberTag);
                Text(reader.ValueSpan);
                return true;
            case JsonTokenType.True:
                Tag(LiveCanonical.TrueTag);
                return true;
            case JsonTokenType.False:
                Tag(LiveCanonical.FalseTag);
                return true;
            case JsonTokenType.Null:
                Tag(LiveCanonical.NullTag);
                return true;
            default:
                return false;
        }
    }

    public int Compare(Member x, Member y)
    {
        var left = _buffer.AsSpan(x.Start + TextHeaderBytes, x.NameLength);
        var right = _buffer.AsSpan(y.Start + TextHeaderBytes, y.NameLength);
        var same = left.CommonPrefixLength(right);
        if (same == left.Length || same == right.Length)
        {
            return left.Length.CompareTo(right.Length);
        }

        return (left[same] >= FourByteLead) != (right[same] >= FourByteLead) && Math.Min(left[same], right[same]) >= PrivateUseLead
            ? right[same].CompareTo(left[same])
            : left[same].CompareTo(right[same]);
    }

    private void Tag(byte tag) => Take(1)[0] = tag;

    private void Int64(long value) => BinaryPrimitives.WriteInt64LittleEndian(Take(sizeof(long)), value);

    private void Text(string value)
    {
        var span = Reserve(TextHeaderBytes + Encoding.UTF8.GetMaxByteCount(value.Length));
        Header(span, Encoding.UTF8.GetBytes(value, span[TextHeaderBytes..]));
    }

    private void Text(ReadOnlySpan<byte> value)
    {
        var span = Reserve(TextHeaderBytes + value.Length);
        value.CopyTo(span[TextHeaderBytes..]);
        Header(span, value.Length);
    }

    private void Text(ref Utf8JsonReader reader)
    {
        var span = Reserve(TextHeaderBytes + reader.ValueSpan.Length);
        Header(span, reader.CopyString(span[TextHeaderBytes..]));
    }

    private void Header(Span<byte> span, int written)
    {
        span[0] = LiveCanonical.PresentTag;
        BinaryPrimitives.WriteInt64LittleEndian(span[1..], written);
        _length += TextHeaderBytes + written;
    }

    private Span<byte> Take(int count)
    {
        var span = Reserve(count);
        _length += count;
        return span[..count];
    }

    private Span<byte> Reserve(int count)
    {
        if (_buffer.Length - _length < count)
        {
            System.Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, _length + count));
        }

        return _buffer.AsSpan(_length);
    }
}
