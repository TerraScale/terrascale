using System.Buffers;

namespace TerraScale.Engine.Storage;

internal enum JsonTokenKind : byte
{
    Undecided,
    Absent,
    Null,
    True,
    False,
    Integer,
    Real,
    Text,
    Array,
    Object,
}

internal static class JsonLookup
{
    private const byte Quote = (byte)'"';
    private const byte Backslash = (byte)'\\';

    private static readonly SearchValues<byte> Structure = SearchValues.Create("\"{}[]"u8);
    private static readonly SearchValues<byte> ScalarEnd = SearchValues.Create(",}] \t\r\n"u8);
    private static readonly SearchValues<byte> RealMarks = SearchValues.Create(".eE"u8);

    public static JsonTokenKind Find(ReadOnlySpan<byte> json, ReadOnlySpan<byte> path, out ReadOnlySpan<byte> token)
    {
        token = default;
        var at = Skip(json, 0);
        while (true)
        {
            if (at >= json.Length)
            {
                return JsonTokenKind.Undecided;
            }

            if (json[at] != (byte)'{')
            {
                return JsonTokenKind.Absent;
            }

            var dot = path.IndexOf((byte)'.');
            var name = dot < 0 ? path : path[..dot];
            at = Member(json, at + 1, name, out var found);
            if (at < 0)
            {
                return JsonTokenKind.Undecided;
            }

            if (!found)
            {
                return JsonTokenKind.Absent;
            }

            if (dot < 0)
            {
                return Token(json, ref at, out token);
            }

            path = path[(dot + 1)..];
        }
    }

    public static JsonTokenKind Token(ReadOnlySpan<byte> json, scoped ref int at, out ReadOnlySpan<byte> token)
    {
        token = default;
        var start = at;
        switch (at < json.Length ? json[at] : (byte)0)
        {
            case Quote:
                var end = json[(start + 1)..].IndexOfAny(Quote, Backslash);
                if (end < 0 || json[start + 1 + end] == Backslash)
                {
                    return JsonTokenKind.Undecided;
                }

                token = json.Slice(start + 1, end);
                at = start + end + 2;
                return JsonTokenKind.Text;
            case (byte)'{':
                token = json[start..];
                return JsonTokenKind.Object;
            case (byte)'[':
                token = json[start..];
                return JsonTokenKind.Array;
            default:
                var length = json[start..].IndexOfAny(ScalarEnd);
                token = length < 0 ? json[start..] : json.Slice(start, length);
                at = start + token.Length;
                return Scalar(token);
        }
    }

    public static int Skip(ReadOnlySpan<byte> json, int at)
    {
        while (at < json.Length && json[at] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
        {
            at++;
        }

        return at;
    }

    public static int SkipValue(ReadOnlySpan<byte> json, int at)
    {
        if (at >= json.Length)
        {
            return -1;
        }

        if (json[at] == Quote)
        {
            return SkipText(json, at + 1);
        }

        if (json[at] is not ((byte)'{' or (byte)'['))
        {
            var length = json[at..].IndexOfAny(ScalarEnd);
            return length <= 0 ? -1 : at + length;
        }

        var depth = 0;
        while (true)
        {
            var next = json[at..].IndexOfAny(Structure);
            if (next < 0)
            {
                return -1;
            }

            at += next + 1;
            switch (json[at - 1])
            {
                case Quote:
                    at = SkipText(json, at);
                    if (at < 0)
                    {
                        return -1;
                    }

                    break;
                case (byte)'{' or (byte)'[':
                    depth++;
                    break;
                default:
                    if (--depth == 0)
                    {
                        return at;
                    }

                    break;
            }
        }
    }

    private static int Member(ReadOnlySpan<byte> json, int at, ReadOnlySpan<byte> name, out bool found)
    {
        found = false;
        at = Skip(json, at);
        if (at < json.Length && json[at] == (byte)'}')
        {
            return at;
        }

        while (at < json.Length && json[at] == Quote)
        {
            var start = at + 1;
            var length = json[start..].IndexOfAny(Quote, Backslash);
            if (length < 0 || json[start + length] == Backslash)
            {
                return -1;
            }

            at = Skip(json, start + length + 1);
            if (at >= json.Length || json[at] != (byte)':')
            {
                return -1;
            }

            at = Skip(json, at + 1);
            if (json.Slice(start, length).SequenceEqual(name))
            {
                found = true;
                return at;
            }

            at = SkipValue(json, at);
            if (at < 0)
            {
                return -1;
            }

            at = Skip(json, at);
            if (at >= json.Length)
            {
                return -1;
            }

            if (json[at] == (byte)'}')
            {
                return at;
            }

            if (json[at] != (byte)',')
            {
                return -1;
            }

            at = Skip(json, at + 1);
        }

        return -1;
    }

    private static int SkipText(ReadOnlySpan<byte> json, int at)
    {
        while (true)
        {
            var next = json[at..].IndexOfAny(Quote, Backslash);
            if (next < 0)
            {
                return -1;
            }

            at += next + 1;
            if (json[at - 1] == Quote)
            {
                return at;
            }

            if (++at > json.Length)
            {
                return -1;
            }
        }
    }

    private static JsonTokenKind Scalar(ReadOnlySpan<byte> token)
    {
        if (token.IsEmpty)
        {
            return JsonTokenKind.Undecided;
        }

        if (token[0] == (byte)'-' || char.IsAsciiDigit((char)token[0]))
        {
            return token.ContainsAny(RealMarks) ? JsonTokenKind.Real : JsonTokenKind.Integer;
        }

        return token.SequenceEqual("true"u8) ? JsonTokenKind.True
            : token.SequenceEqual("false"u8) ? JsonTokenKind.False
            : token.SequenceEqual("null"u8) ? JsonTokenKind.Null
            : JsonTokenKind.Undecided;
    }
}
