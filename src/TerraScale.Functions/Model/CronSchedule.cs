using System.Globalization;

namespace TerraScale.Functions.Model;

public sealed class CronSchedule
{
    private readonly bool[] minutes;
    private readonly bool[] hours;
    private readonly bool[] daysOfMonth;
    private readonly bool[] months;
    private readonly bool[] daysOfWeek;
    private readonly bool domWildcard;
    private readonly bool dowWildcard;
    private readonly TimeZoneInfo timeZone;

    private CronSchedule(
        string expression,
        TimeZoneInfo timeZone,
        bool[] minutes,
        bool[] hours,
        bool[] daysOfMonth,
        bool[] months,
        bool[] daysOfWeek,
        bool domWildcard,
        bool dowWildcard)
    {
        Expression = expression;
        this.timeZone = timeZone;
        this.minutes = minutes;
        this.hours = hours;
        this.daysOfMonth = daysOfMonth;
        this.months = months;
        this.daysOfWeek = daysOfWeek;
        this.domWildcard = domWildcard;
        this.dowWildcard = dowWildcard;
    }

    public string Expression { get; }

    public string TimeZoneId => timeZone.Id;

    public static bool TryParse(string? expression, string? timeZoneId, out CronSchedule? schedule, out string error)
    {
        schedule = null;
        if (string.IsNullOrWhiteSpace(expression))
        {
            error = "cron expression is required.";
            return false;
        }

        var tzId = string.IsNullOrWhiteSpace(timeZoneId) ? "UTC" : timeZoneId.Trim();
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(tzId, out var tz))
        {
            error = $"unknown timezone '{tzId}'.";
            return false;
        }

        var parts = expression.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 5)
        {
            error = "cron expression must have 5 fields: minute hour day-of-month month day-of-week.";
            return false;
        }

        if (!TryParseField(parts[0], 0, 59, null, false, out var minutes, out _, out error)
            || !TryParseField(parts[1], 0, 23, null, false, out var hours, out _, out error)
            || !TryParseField(parts[2], 1, 31, null, false, out var daysOfMonth, out var domWild, out error)
            || !TryParseField(parts[3], 1, 12, MonthNames, false, out var months, out _, out error)
            || !TryParseField(parts[4], 0, 6, DayNames, true, out var daysOfWeek, out var dowWild, out error))
        {
            return false;
        }

        schedule = new CronSchedule(string.Join(' ', parts), tz, minutes, hours, daysOfMonth, months, daysOfWeek, domWild, dowWild);
        error = string.Empty;
        return true;
    }

    public bool MatchesLocal(int year, int month, int day, int hour, int minute)
    {
        if (!months[month] || !hours[hour] || !minutes[minute])
        {
            return false;
        }

        var dow = (int)new DateOnly(year, month, day).DayOfWeek;
        if (domWildcard && dowWildcard)
        {
            return true;
        }

        if (domWildcard)
        {
            return daysOfWeek[dow];
        }

        if (dowWildcard)
        {
            return daysOfMonth[day];
        }

        return daysOfMonth[day] || daysOfWeek[dow];
    }

    public DateTimeOffset? NextAfter(DateTimeOffset afterUtc)
    {
        var startUtc = new DateTimeOffset(afterUtc.UtcDateTime.Year, afterUtc.UtcDateTime.Month, afterUtc.UtcDateTime.Day, afterUtc.UtcDateTime.Hour, afterUtc.UtcDateTime.Minute, 0, TimeSpan.Zero).AddMinutes(1);
        var limit = startUtc.AddYears(4);
        var current = startUtc;
        while (current <= limit)
        {
            var local = TimeZoneInfo.ConvertTime(current, timeZone);
            if (!months[local.Month])
            {
                current = NextMonthBoundaryUtc(current, local);
                continue;
            }

            if (!MatchesDay(local.Year, local.Month, local.Day))
            {
                current = current.AddHours(Math.Max(1, 24 - local.Hour)).AddMinutes(-local.Minute);
                continue;
            }

            if (!hours[local.Hour])
            {
                current = current.AddMinutes(Math.Max(1, 60 - local.Minute));
                continue;
            }

            if (minutes[local.Minute])
            {
                var earlier = current.AddHours(-1);
                var prevLocal = TimeZoneInfo.ConvertTime(earlier, timeZone);
                if (timeZone.IsAmbiguousTime(local.DateTime)
                    && prevLocal.Year == local.Year
                    && prevLocal.Month == local.Month
                    && prevLocal.Day == local.Day
                    && prevLocal.Hour == local.Hour
                    && prevLocal.Minute == local.Minute)
                {
                    current = current.AddMinutes(1);
                    continue;
                }

                return current;
            }

            current = current.AddMinutes(1);
        }

        return null;
    }

    public bool IsDueAtMinute(DateTimeOffset minuteUtc)
    {
        var rounded = new DateTimeOffset(minuteUtc.UtcDateTime.Year, minuteUtc.UtcDateTime.Month, minuteUtc.UtcDateTime.Day, minuteUtc.UtcDateTime.Hour, minuteUtc.UtcDateTime.Minute, 0, TimeSpan.Zero);
        var local = TimeZoneInfo.ConvertTime(rounded, timeZone);
        if (!MatchesLocal(local.Year, local.Month, local.Day, local.Hour, local.Minute))
        {
            return false;
        }

        if (timeZone.IsAmbiguousTime(local.DateTime))
        {
            var prevLocal = TimeZoneInfo.ConvertTime(rounded.AddHours(-1), timeZone);
            if (prevLocal.Year == local.Year
                && prevLocal.Month == local.Month
                && prevLocal.Day == local.Day
                && prevLocal.Hour == local.Hour
                && prevLocal.Minute == local.Minute)
            {
                return false;
            }
        }

        return true;
    }

    private DateTimeOffset NextMonthBoundaryUtc(DateTimeOffset currentUtc, DateTimeOffset local)
    {
        var next = new DateTime(local.Year, local.Month, 1, 0, 0, 0, DateTimeKind.Unspecified).AddMonths(1);
        var offset = timeZone.GetUtcOffset(next);
        var candidate = new DateTimeOffset(next, offset).ToUniversalTime().AddHours(-2);
        return candidate > currentUtc ? candidate : currentUtc.AddDays(1);
    }

    private bool MatchesDay(int year, int month, int day)
    {
        var dow = (int)new DateOnly(year, month, day).DayOfWeek;
        if (domWildcard && dowWildcard)
        {
            return true;
        }

        if (domWildcard)
        {
            return daysOfWeek[dow];
        }

        if (dowWildcard)
        {
            return daysOfMonth[day];
        }

        return daysOfMonth[day] || daysOfWeek[dow];
    }

    private static readonly Dictionary<string, int> MonthNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["JAN"] = 1, ["FEB"] = 2, ["MAR"] = 3, ["APR"] = 4, ["MAY"] = 5, ["JUN"] = 6,
        ["JUL"] = 7, ["AUG"] = 8, ["SEP"] = 9, ["OCT"] = 10, ["NOV"] = 11, ["DEC"] = 12,
    };

    private static readonly Dictionary<string, int> DayNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SUN"] = 0, ["MON"] = 1, ["TUE"] = 2, ["WED"] = 3, ["THU"] = 4, ["FRI"] = 5, ["SAT"] = 6,
    };

    private static bool TryParseField(
        string token,
        int min,
        int max,
        Dictionary<string, int>? names,
        bool wrapSevenToZero,
        out bool[] values,
        out bool isWildcard,
        out string error)
    {
        values = new bool[max + 1];
        isWildcard = token is "*" or "?";
        error = string.Empty;
        if (isWildcard)
        {
            for (var i = min; i <= max; i++)
            {
                values[i] = true;
            }

            return true;
        }

        foreach (var part in token.Split(','))
        {
            if (part.Length == 0)
            {
                error = $"invalid cron field '{token}'.";
                return false;
            }

            var slash = part.Split('/');
            if (slash.Length > 2)
            {
                error = $"invalid cron step '{part}'.";
                return false;
            }

            var step = 1;
            if (slash.Length == 2 && (!int.TryParse(slash[1], NumberStyles.None, CultureInfo.InvariantCulture, out step) || step <= 0 || step > max - min + 1))
            {
                error = $"invalid cron step '{part}'.";
                return false;
            }

            int start;
            int end;
            var rangeText = slash[0];
            if (rangeText is "*" or "?")
            {
                start = min;
                end = max;
            }
            else if (rangeText.Split('-') is [var loText, var hiText])
            {
                if (!TryParseValue(loText, min, max, names, wrapSevenToZero, out start)
                    || !TryParseValue(hiText, min, max, names, wrapSevenToZero, out end)
                    || start > end)
                {
                    error = $"invalid cron range '{part}'.";
                    return false;
                }
            }
            else if (TryParseValue(rangeText, min, max, names, wrapSevenToZero, out var single))
            {
                start = single;
                end = slash.Length == 2 ? max : single;
            }
            else
            {
                error = $"invalid cron value '{part}'.";
                return false;
            }

            for (var v = start; v <= end; v += step)
            {
                values[v] = true;
            }
        }

        return true;
    }

    private static bool TryParseValue(string text, int min, int max, Dictionary<string, int>? names, bool wrapSevenToZero, out int value)
    {
        if (names is not null && names.TryGetValue(text, out value))
        {
            return true;
        }

        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value))
        {
            return false;
        }

        if (wrapSevenToZero && value == 7)
        {
            value = 0;
        }

        return value >= min && value <= max;
    }
}
