using System.Text.Json;

namespace TerraScale.Sdk;

public static class TerraScaleJsonTime
{
    private const int MaximumLength = 42;
    private const int MaximumEscapedLength = MaximumLength * 6;
    private static readonly long MaximumOffsetTicks = TimeSpan.FromHours(14).Ticks;

    private enum Zone
    {
        None,
        Utc,
        Offset,
    }

    public static DateTimeOffset ReadDateTimeOffset(ref Utf8JsonReader reader)
    {
        Span<byte> buffer = stackalloc byte[MaximumEscapedLength];
        if (!TryParse(buffer[..Copy(ref reader, buffer)], out var ticks, out var offset, out _))
        {
            throw new JsonException("The JSON value is not in a supported DateTimeOffset format.");
        }
        return new DateTimeOffset(ticks, offset);
    }

    public static DateTime ReadDateTime(ref Utf8JsonReader reader)
    {
        Span<byte> buffer = stackalloc byte[MaximumEscapedLength];
        if (!TryParse(buffer[..Copy(ref reader, buffer)], out var ticks, out var offset, out var zone))
        {
            throw new JsonException("The JSON value is not in a supported DateTime format.");
        }
        if (zone == Zone.Offset)
        {
            return new DateTime(ticks - offset.Ticks, DateTimeKind.Local);
        }
        return new DateTime(ticks, zone == Zone.Utc ? DateTimeKind.Utc : DateTimeKind.Unspecified);
    }

    public static void WriteDateTime(Utf8JsonWriter writer, DateTime value) =>
        Write(writer, value, value.Kind == DateTimeKind.Utc ? Zone.Utc : value.Kind == DateTimeKind.Local ? Zone.Offset : Zone.None, TimeSpan.Zero);

    public static void WriteDateTimeOffset(Utf8JsonWriter writer, DateTimeOffset value) =>
        Write(writer, value.DateTime, Zone.Offset, value.Offset);

    private static void Write(Utf8JsonWriter writer, DateTime clock, Zone zone, TimeSpan offset)
    {
        ArgumentNullException.ThrowIfNull(writer);
        Span<byte> buffer = stackalloc byte[40];
        var length = 0;
        buffer[length++] = (byte)'"';
        Put(buffer, ref length, clock.Year, 4);
        buffer[length++] = (byte)'-';
        Put(buffer, ref length, clock.Month, 2);
        buffer[length++] = (byte)'-';
        Put(buffer, ref length, clock.Day, 2);
        buffer[length++] = (byte)'T';
        Put(buffer, ref length, clock.Hour, 2);
        buffer[length++] = (byte)':';
        Put(buffer, ref length, clock.Minute, 2);
        buffer[length++] = (byte)':';
        Put(buffer, ref length, clock.Second, 2);
        var fraction = (int)(clock.Ticks % TimeSpan.TicksPerSecond);
        if (fraction != 0)
        {
            buffer[length++] = (byte)'.';
            Put(buffer, ref length, fraction, 7);
            while (buffer[length - 1] == (byte)'0')
            {
                length--;
            }
        }
        if (zone == Zone.Utc)
        {
            buffer[length++] = (byte)'Z';
        }
        else if (zone == Zone.Offset)
        {
            var minutes = (int)(offset.Ticks / TimeSpan.TicksPerMinute);
            buffer[length++] = minutes < 0 ? (byte)'-' : (byte)'+';
            minutes = Math.Abs(minutes);
            Put(buffer, ref length, minutes / 60, 2);
            buffer[length++] = (byte)':';
            Put(buffer, ref length, minutes % 60, 2);
        }
        buffer[length++] = (byte)'"';
        writer.WriteRawValue(buffer[..length], skipInputValidation: true);
    }

    private static int Copy(ref Utf8JsonReader reader, scoped Span<byte> buffer)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException("Cannot get the value of a token type '" + reader.TokenType.ToString() + "' as a string.");
        }
        var length = reader.HasValueSequence ? reader.ValueSequence.Length : reader.ValueSpan.Length;
        return length > (reader.ValueIsEscaped ? MaximumEscapedLength : MaximumLength) ? 0 : reader.CopyString(buffer);
    }

    private static bool TryParse(ReadOnlySpan<byte> text, out long ticks, out TimeSpan offset, out Zone zone)
    {
        ticks = 0;
        offset = TimeSpan.Zero;
        zone = Zone.None;
        if (text.Length is < 10 or > MaximumLength
            || !TryDigits(text, 0, 4, out var year) || text[4] != (byte)'-'
            || !TryDigits(text, 5, 2, out var month) || text[7] != (byte)'-'
            || !TryDigits(text, 8, 2, out var day))
        {
            return false;
        }
        int hour = 0, minute = 0, second = 0;
        long fraction = 0;
        if (text.Length > 10)
        {
            if (text.Length < 16 || text[10] != (byte)'T'
                || !TryDigits(text, 11, 2, out hour) || text[13] != (byte)':'
                || !TryDigits(text, 14, 2, out minute))
            {
                return false;
            }
            var index = 16;
            if (index < text.Length && text[index] == (byte)':')
            {
                if (!TryDigits(text, index + 1, 2, out second))
                {
                    return false;
                }
                index += 3;
                if (index < text.Length && text[index] == (byte)'.')
                {
                    index++;
                    var digits = 0;
                    while (index < text.Length && IsDigit(text[index]))
                    {
                        if (digits < 7)
                        {
                            fraction = (fraction * 10) + (text[index] - (byte)'0');
                        }
                        digits++;
                        index++;
                    }
                    if (digits == 0)
                    {
                        return false;
                    }
                    for (var scale = Math.Min(digits, 7); scale < 7; scale++)
                    {
                        fraction *= 10;
                    }
                }
            }
            if (index < text.Length && !TryZone(text[index..], ref offset, ref zone))
            {
                return false;
            }
        }
        if (year < 1 || month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month)
            || hour > 23 || minute > 59 || second > 59)
        {
            return false;
        }
        ticks = new DateTime(year, month, day, hour, minute, second, DateTimeKind.Unspecified).Ticks + fraction;
        var utc = ticks - offset.Ticks;
        return utc >= DateTime.MinValue.Ticks && utc <= DateTime.MaxValue.Ticks;
    }

    private static bool TryZone(ReadOnlySpan<byte> text, ref TimeSpan offset, ref Zone zone)
    {
        if (text.Length == 1 && text[0] == (byte)'Z')
        {
            zone = Zone.Utc;
            return true;
        }
        if (text[0] is not ((byte)'+' or (byte)'-') || !TryDigits(text, 1, 2, out var hours))
        {
            return false;
        }
        var minutes = 0;
        if (text.Length != 3 && (text.Length != 6 || text[3] != (byte)':' || !TryDigits(text, 4, 2, out minutes) || minutes > 59))
        {
            return false;
        }
        var ticks = new TimeSpan(hours, minutes, 0).Ticks;
        if (ticks > MaximumOffsetTicks)
        {
            return false;
        }
        offset = new TimeSpan(text[0] == (byte)'-' ? -ticks : ticks);
        zone = Zone.Offset;
        return true;
    }

    private static bool TryDigits(ReadOnlySpan<byte> text, int start, int count, out int value)
    {
        value = 0;
        if (start + count > text.Length)
        {
            return false;
        }
        for (var i = start; i < start + count; i++)
        {
            if (!IsDigit(text[i]))
            {
                return false;
            }
            value = (value * 10) + (text[i] - (byte)'0');
        }
        return true;
    }

    private static bool IsDigit(byte value) => (uint)(value - (byte)'0') <= 9;

    private static void Put(Span<byte> buffer, ref int length, int value, int digits)
    {
        for (var i = length + digits - 1; i >= length; i--)
        {
            buffer[i] = (byte)('0' + (value % 10));
            value /= 10;
        }
        length += digits;
    }
}
