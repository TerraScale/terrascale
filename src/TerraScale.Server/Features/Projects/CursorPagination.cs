using System.Buffers.Text;
using System.ComponentModel;
using System.Globalization;
using System.Text;

namespace TerraScale.Server;

public readonly record struct PageRequest(int Limit, int Offset);

public readonly record struct PageRequestInvalid(string Message);

public readonly union PageRequestOutcome(PageRequest, PageRequestInvalid);

public sealed record PageQuery(
    [property: Description(CursorPagination.LimitDescription)] int? Limit = null,
    [property: Description(CursorPagination.CursorDescription)] string? Cursor = null);

public static class CursorPagination
{
    public const int DefaultLimit = 1000;
    public const int MaxLimit = 1000;

    public const string LimitDescription = "Page size, 1-1000 (default 1000).";

    public const string CursorDescription = "Opaque nextCursor from the previous page.";

    private const string OffsetPrefix = "o:";

    public static PageRequestOutcome Parse(PageQuery query) => Parse(query.Limit, query.Cursor);

    public static PageRequestOutcome Parse(int? limit, string? cursor)
    {
        if (limit is < 1 or > MaxLimit)
        {
            return new PageRequestInvalid($"limit must be an integer between 1 and {MaxLimit}.");
        }

        var offset = 0;
        if (cursor is { Length: > 0 })
        {
            if (DecodeOffset(cursor) is not { } decoded)
            {
                return new PageRequestInvalid("cursor is invalid.");
            }

            offset = decoded;
        }

        return new PageRequest(limit ?? DefaultLimit, offset);
    }

    public static string? NextCursor(PageRequest page, int returned, long total)
    {
        var next = (long)page.Offset + returned;
        return returned >= page.Limit && next < total && next <= int.MaxValue ? EncodeOffset((int)next) : null;
    }

    public static string EncodeOffset(int offset) =>
        Base64Url.EncodeToString(Encoding.ASCII.GetBytes(OffsetPrefix + offset.ToString(CultureInfo.InvariantCulture)));

    private static int? DecodeOffset(string cursor)
    {
        if (cursor.Length > 64 || !Base64Url.IsValid(cursor))
        {
            return null;
        }

        Span<byte> buffer = stackalloc byte[64];
        if (!Base64Url.TryDecodeFromChars(cursor, buffer, out var written))
        {
            return null;
        }

        var text = Encoding.ASCII.GetString(buffer[..written]);
        return text.StartsWith(OffsetPrefix, StringComparison.Ordinal)
            && int.TryParse(text.AsSpan(OffsetPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var offset)
            && offset >= 0
                ? offset
                : null;
    }
}
