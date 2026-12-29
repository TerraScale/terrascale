using System.Globalization;

namespace TerraScale.Dashboard.Pages.Apps.Models;

public static class AppOperationsFormat
{
    public static string ExactTime(DateTimeOffset value) => AppFormat.ExactTime(value);

    public static string IsoTime(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    public static string RelativeTime(DateTimeOffset value, DateTimeOffset now) =>
        AppFormat.RelativeTime(value, now);

    public static bool IsWildcardHost(string? host) =>
        host is { Length: > 2 } && host.StartsWith("*.", StringComparison.Ordinal);

    public static string ShortDigest(string? value) =>
        value is { Length: > 12 } ? value[..12] : value ?? string.Empty;

    public static string AppendQuery(string url, string name, string value)
    {
        var separator = url.Contains('?', StringComparison.Ordinal) ? '&' : '?';
        return $"{url}{separator}{Uri.EscapeDataString(name)}={Uri.EscapeDataString(value)}";
    }

    public static string DescribeCron(string? expression)
    {
        if (string.IsNullOrWhiteSpace(expression))
        {
            return "Unknown schedule";
        }

        var parts = expression.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 5)
        {
            return expression.Trim();
        }

        var (minute, hour, dom, month, dow) = (parts[0], parts[1], parts[2], parts[3], parts[4]);

        if (minute == "*" && hour == "*" && dom == "*" && month == "*" && dow == "*")
        {
            return "Every minute";
        }

        if (minute.StartsWith("*/", StringComparison.Ordinal)
            && int.TryParse(minute[2..], NumberStyles.None, CultureInfo.InvariantCulture, out var everyMin)
            && everyMin > 0
            && hour == "*" && dom == "*" && month == "*" && dow == "*")
        {
            return everyMin == 1
                ? "Every minute"
                : string.Create(CultureInfo.InvariantCulture, $"Every {everyMin} minutes");
        }

        if (int.TryParse(minute, NumberStyles.None, CultureInfo.InvariantCulture, out var fixedMin)
            && fixedMin is >= 0 and <= 59
            && hour == "*" && dom == "*" && month == "*" && dow == "*")
        {
            return fixedMin == 0
                ? "Every hour"
                : string.Create(CultureInfo.InvariantCulture, $"Every hour at :{fixedMin:00}");
        }

        if (int.TryParse(minute, NumberStyles.None, CultureInfo.InvariantCulture, out var stepHourMin)
            && stepHourMin is >= 0 and <= 59
            && hour.StartsWith("*/", StringComparison.Ordinal)
            && int.TryParse(hour[2..], NumberStyles.None, CultureInfo.InvariantCulture, out var everyHours)
            && everyHours > 0
            && dom == "*" && month == "*" && dow == "*")
        {
            var baseText = everyHours == 1
                ? "Every hour"
                : string.Create(CultureInfo.InvariantCulture, $"Every {everyHours} hours");
            return stepHourMin == 0
                ? baseText
                : string.Create(CultureInfo.InvariantCulture, $"{baseText} at :{stepHourMin:00}");
        }

        if (int.TryParse(minute, NumberStyles.None, CultureInfo.InvariantCulture, out var atMin)
            && atMin is >= 0 and <= 59
            && int.TryParse(hour, NumberStyles.None, CultureInfo.InvariantCulture, out var atHour)
            && atHour is >= 0 and <= 23)
        {
            var clock = string.Create(CultureInfo.InvariantCulture, $"{atHour:00}:{atMin:00}");

            if (dom == "*" && month == "*" && dow == "*")
            {
                return $"Every day at {clock}";
            }

            if (dom == "*" && month == "*" && dow is "1-5" or "MON-FRI")
            {
                return $"Weekdays at {clock}";
            }

            if (dom == "*" && month == "*" && TryDescribeDayOfWeek(dow, out var weekday))
            {
                return $"Every {weekday} at {clock}";
            }

            if (int.TryParse(dom, NumberStyles.None, CultureInfo.InvariantCulture, out var dayOfMonth)
                && dayOfMonth is >= 1 and <= 31
                && month == "*" && dow == "*")
            {
                return $"Monthly on day {Ordinal(dayOfMonth)} at {clock}";
            }

            if (int.TryParse(dom, NumberStyles.None, CultureInfo.InvariantCulture, out var yearDay)
                && yearDay is >= 1 and <= 31
                && TryDescribeMonth(month, out var monthName)
                && dow == "*")
            {
                return $"Yearly on {monthName} {yearDay} at {clock}";
            }
        }

        return expression.Trim();
    }

    private static bool TryDescribeDayOfWeek(string raw, out string label)
    {
        label = raw.ToUpperInvariant() switch
        {
            "0" or "7" or "SUN" => "Sunday",
            "1" or "MON" => "Monday",
            "2" or "TUE" => "Tuesday",
            "3" or "WED" => "Wednesday",
            "4" or "THU" => "Thursday",
            "5" or "FRI" => "Friday",
            "6" or "SAT" => "Saturday",
            _ => string.Empty,
        };
        return label.Length > 0;
    }

    private static bool TryDescribeMonth(string raw, out string label)
    {
        label = raw.ToUpperInvariant() switch
        {
            "1" or "JAN" => "January",
            "2" or "FEB" => "February",
            "3" or "MAR" => "March",
            "4" or "APR" => "April",
            "5" or "MAY" => "May",
            "6" or "JUN" => "June",
            "7" or "JUL" => "July",
            "8" or "AUG" => "August",
            "9" or "SEP" => "September",
            "10" or "OCT" => "October",
            "11" or "NOV" => "November",
            "12" or "DEC" => "December",
            _ => string.Empty,
        };
        return label.Length > 0;
    }

    private static string Ordinal(int day)
    {
        var mod100 = day % 100;
        var suffix = mod100 is >= 11 and <= 13
            ? "th"
            : (day % 10) switch
            {
                1 => "st",
                2 => "nd",
                3 => "rd",
                _ => "th",
            };
        return string.Create(CultureInfo.InvariantCulture, $"{day}{suffix}");
    }
}
