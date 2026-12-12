using System.Globalization;

namespace TerraScale.Apps;

public static class AppDate
{
    public static DateOnly Today(this Request request, int offsetMinutes = 0) =>
        DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeSeconds(request.UnixTime).UtcDateTime.AddMinutes(offsetMinutes));

    public static string Iso(this DateOnly value) =>
        value.Year.ToString("D4", CultureInfo.InvariantCulture) + "-" +
        value.Month.ToString("D2", CultureInfo.InvariantCulture) + "-" +
        value.Day.ToString("D2", CultureInfo.InvariantCulture);

    public static bool TryParse(string text, out DateOnly date)
    {
        date = default;
        if (text is not { Length: 10 } || text[4] != '-' || text[7] != '-'
            || !int.TryParse(text.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var year)
            || !int.TryParse(text.AsSpan(5, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var month)
            || !int.TryParse(text.AsSpan(8, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var day)
            || year < 1 || month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month))
        {
            return false;
        }
        date = new DateOnly(year, month, day);
        return true;
    }
}
