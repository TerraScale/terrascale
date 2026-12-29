using System.Collections.Frozen;
using System.Globalization;
using System.Numerics;

namespace TerraScale.Hosting;

public readonly union CronParseResult(CronSchedule, HostingError);

public sealed class CronSchedule
{
    private const int MaxYearsToSearch = 400;
    private const int MaxInvalidGapMinutes = 48 * 60;

    private static readonly int[] MaxDaysInMonth = [0, 31, 29, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31];

    private static readonly FrozenDictionary<string, int> MonthNames = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
    {
        ["JAN"] = 1, ["FEB"] = 2, ["MAR"] = 3, ["APR"] = 4,
        ["MAY"] = 5, ["JUN"] = 6, ["JUL"] = 7, ["AUG"] = 8,
        ["SEP"] = 9, ["OCT"] = 10, ["NOV"] = 11, ["DEC"] = 12,
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, int> DayNames = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
    {
        ["SUN"] = 0, ["MON"] = 1, ["TUE"] = 2, ["WED"] = 3,
        ["THU"] = 4, ["FRI"] = 5, ["SAT"] = 6,
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private readonly ulong _minutes;
    private readonly ulong _hours;
    private readonly ulong _daysOfMonth;
    private readonly ulong _months;
    private readonly ulong _daysOfWeek;
    private readonly bool _domWildcard;
    private readonly bool _dowWildcard;
    private readonly bool _hasPossibleDate;

    private CronSchedule(
        string expression,
        string timezone,
        TimeZoneInfo timeZoneInfo,
        ulong minutes,
        ulong hours,
        ulong daysOfMonth,
        ulong months,
        ulong daysOfWeek,
        bool domWildcard,
        bool dowWildcard)
    {
        Expression = expression;
        Timezone = timezone;
        Zone = timeZoneInfo;
        _minutes = minutes;
        _hours = hours;
        _daysOfMonth = daysOfMonth;
        _months = months;
        _daysOfWeek = daysOfWeek;
        _domWildcard = domWildcard;
        _dowWildcard = dowWildcard;
        _hasPossibleDate = ComputeHasPossibleDate();
    }

    public string Expression { get; }
    public string Timezone { get; }
    public TimeZoneInfo Zone { get; }

    public static CronParseResult Parse(string expression, string timezone)
    {
        if (string.IsNullOrWhiteSpace(timezone))
        {
            return HostingError.Invalid("timezone is required. Use an IANA identifier such as \"UTC\" or \"America/Sao_Paulo\".");
        }

        if (!TimeZoneInfo.TryFindSystemTimeZoneById(timezone.Trim(), out var tz))
        {
            return HostingError.Invalid($"timezone \"{timezone}\" was not found. Use an IANA identifier such as \"UTC\", \"America/Sao_Paulo\" or \"America/New_York\".");
        }

        if (string.IsNullOrWhiteSpace(expression))
        {
            return HostingError.Invalid("schedule is required. Use five fields (minute hour day month weekday) or @hourly, @daily, @weekly, @monthly.");
        }

        var trimmed = expression.Trim();
        var expanded = trimmed.ToLowerInvariant() switch
        {
            "@hourly" => "0 * * * *",
            "@daily" => "0 0 * * *",
            "@weekly" => "0 0 * * 0",
            "@monthly" => "0 0 1 * *",
            _ when trimmed[0] == '@' => null,
            _ => trimmed,
        };

        if (expanded is null)
        {
            return HostingError.Invalid($"schedule \"{trimmed}\" is not supported. Use @hourly, @daily, @weekly, @monthly or a five-field cron expression.");
        }

        var fields = expanded.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != 5)
        {
            return HostingError.Invalid("schedule must have five fields: minute hour day-of-month month day-of-week.");
        }

        if (!TryParseField(fields[0], 0, 59, null, false, out var minutes, out var err))
        {
            return HostingError.Invalid($"schedule minute field {err}");
        }

        if (!TryParseField(fields[1], 0, 23, null, false, out var hours, out err))
        {
            return HostingError.Invalid($"schedule hour field {err}");
        }

        if (!TryParseField(fields[2], 1, 31, null, false, out var dom, out err))
        {
            return HostingError.Invalid($"schedule day-of-month field {err}");
        }

        if (!TryParseField(fields[3], 1, 12, MonthNames, false, out var months, out err))
        {
            return HostingError.Invalid($"schedule month field {err}");
        }

        if (!TryParseField(fields[4], 0, 7, DayNames, true, out var dow, out err))
        {
            return HostingError.Invalid($"schedule day-of-week field {err}");
        }

        var domWildcard = fields[2] == "*";
        var dowWildcard = fields[4] == "*";

        return new CronSchedule(
            trimmed,
            timezone.Trim(),
            tz,
            minutes,
            hours,
            dom,
            months,
            dow,
            domWildcard,
            dowWildcard);
    }

    public DateTimeOffset? Next(DateTimeOffset after)
    {
        if (!_hasPossibleDate)
        {
            return null;
        }

        var afterUtc = after.ToUniversalTime();
        var localNow = TimeZoneInfo.ConvertTime(afterUtc, Zone).DateTime;
        var year = localNow.Year;
        var month = localNow.Month;
        var day = localNow.Day;
        var hour = localNow.Hour;
        var minute = localNow.Minute;
        var maxYear = Math.Min(DateTime.MaxValue.Year, year + MaxYearsToSearch);

        while (year <= maxYear)
        {
            var nextMonth = NextSetBit(_months, month, 12);
            if (nextMonth < 0)
            {
                year++;
                month = 1;
                day = 1;
                hour = 0;
                minute = 0;
                continue;
            }

            if (nextMonth != month)
            {
                month = nextMonth;
                day = 1;
                hour = 0;
                minute = 0;
            }

            var daysInMonth = DateTime.DaysInMonth(year, month);
            var matchedDay = -1;
            for (var d = day; d <= daysInMonth; d++)
            {
                if (MatchesDay(year, month, d))
                {
                    matchedDay = d;
                    break;
                }
            }

            if (matchedDay < 0)
            {
                if (month == 12)
                {
                    year++;
                    month = 1;
                }
                else
                {
                    month++;
                }

                day = 1;
                hour = 0;
                minute = 0;
                continue;
            }

            if (matchedDay != day)
            {
                day = matchedDay;
                hour = 0;
                minute = 0;
            }

            while (hour <= 23)
            {
                var nextHour = NextSetBit(_hours, hour, 23);
                if (nextHour < 0)
                {
                    break;
                }

                if (nextHour != hour)
                {
                    hour = nextHour;
                    minute = 0;
                }

                while (minute <= 59)
                {
                    var nextMinute = NextSetBit(_minutes, minute, 59);
                    if (nextMinute < 0)
                    {
                        break;
                    }

                    var candidateLocal = new DateTime(year, month, day, nextHour, nextMinute, 0, DateTimeKind.Unspecified);
                    var resolved = ResolveLocal(candidateLocal);
                    if (resolved is { } instant && instant.ToUniversalTime() > afterUtc)
                    {
                        return instant;
                    }

                    minute = nextMinute + 1;
                }

                hour++;
                minute = 0;
            }

            var nextDate = new DateOnly(year, month, day);
            if (nextDate == DateOnly.MaxValue)
            {
                return null;
            }

            nextDate = nextDate.AddDays(1);
            year = nextDate.Year;
            month = nextDate.Month;
            day = nextDate.Day;
            hour = 0;
            minute = 0;
        }

        return null;
    }

    private bool ComputeHasPossibleDate()
    {
        if (!_domWildcard && _dowWildcard)
        {
            for (var m = 1; m <= 12; m++)
            {
                if ((_months & (1UL << m)) == 0)
                {
                    continue;
                }

                for (var d = 1; d <= MaxDaysInMonth[m]; d++)
                {
                    if ((_daysOfMonth & (1UL << d)) != 0)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        return _months != 0 && _daysOfMonth != 0 && _daysOfWeek != 0 && _hours != 0 && _minutes != 0;
    }

    private bool MatchesDay(int year, int month, int day)
    {
        var domMatch = (_daysOfMonth & (1UL << day)) != 0;
        var dow = (int)new DateOnly(year, month, day).DayOfWeek;
        var dowMatch = (_daysOfWeek & (1UL << dow)) != 0;

        if (!_domWildcard && !_dowWildcard)
        {
            return domMatch || dowMatch;
        }

        if (!_domWildcard)
        {
            return domMatch;
        }

        if (!_dowWildcard)
        {
            return dowMatch;
        }

        return true;
    }

    private DateTimeOffset? ResolveLocal(DateTime local)
    {
        if (Zone.IsInvalidTime(local))
        {
            return ResolveSkippedLocal(local);
        }

        return ResolveValidLocal(local);
    }

    private DateTimeOffset ResolveValidLocal(DateTime local)
    {
        if (Zone.IsAmbiguousTime(local))
        {
            var offsets = Zone.GetAmbiguousTimeOffsets(local);
            var earliestOffset = offsets[0];
            for (var i = 1; i < offsets.Length; i++)
            {
                if (offsets[i] > earliestOffset)
                {
                    earliestOffset = offsets[i];
                }
            }

            return new DateTimeOffset(local, earliestOffset);
        }

        return new DateTimeOffset(local, Zone.GetUtcOffset(local));
    }

    private DateTimeOffset? ResolveSkippedLocal(DateTime invalidLocal)
    {
        var probe = invalidLocal;
        var jumped = false;
        for (var elapsed = 0; elapsed < MaxInvalidGapMinutes; elapsed += 15)
        {
            if (DateTime.MaxValue - probe < TimeSpan.FromMinutes(15))
            {
                return null;
            }

            probe = probe.AddMinutes(15);
            if (!Zone.IsInvalidTime(probe))
            {
                jumped = true;
                break;
            }
        }

        if (!jumped)
        {
            return null;
        }

        while (probe > invalidLocal)
        {
            var prev = probe.AddMinutes(-1);
            if (Zone.IsInvalidTime(prev))
            {
                break;
            }

            probe = prev;
        }

        return ResolveValidLocal(probe);
    }

    private static int NextSetBit(ulong mask, int start, int max)
    {
        if (start > max)
        {
            return -1;
        }

        var shifted = mask >> start;
        if (shifted == 0)
        {
            return -1;
        }

        var value = start + BitOperations.TrailingZeroCount(shifted);
        return value <= max ? value : -1;
    }

    private static bool TryParseField(
        string field,
        int min,
        int max,
        FrozenDictionary<string, int>? names,
        bool foldSevenToZero,
        out ulong mask,
        out string error)
    {
        mask = 0;
        error = string.Empty;
        var parts = field.Split(',');
        foreach (var rawPart in parts)
        {
            if (rawPart.Length == 0)
            {
                error = $"contains an empty list entry in \"{field}\".";
                return false;
            }

            var slashIndex = rawPart.IndexOf('/');
            string rangePart;
            var step = 1;
            if (slashIndex >= 0)
            {
                if (rawPart.IndexOf('/', slashIndex + 1) >= 0)
                {
                    error = $"has an invalid step expression \"{rawPart}\".";
                    return false;
                }

                rangePart = rawPart[..slashIndex];
                var stepText = rawPart[(slashIndex + 1)..];
                if (!int.TryParse(stepText, NumberStyles.None, CultureInfo.InvariantCulture, out step) || step <= 0 || step > max - min + 1)
                {
                    error = $"has an invalid step \"{stepText}\". Use a positive integer between 1 and {max - min + 1}.";
                    return false;
                }
            }
            else
            {
                rangePart = rawPart;
            }

            int start;
            int end;
            if (rangePart == "*")
            {
                start = min;
                end = max;
            }
            else
            {
                var dashIndex = rangePart.IndexOf('-');
                if (dashIndex >= 0)
                {
                    if (rangePart.IndexOf('-', dashIndex + 1) >= 0)
                    {
                        error = $"has an invalid range \"{rangePart}\".";
                        return false;
                    }

                    if (!TryParseValue(rangePart[..dashIndex], min, max, names, out start)
                        || !TryParseValue(rangePart[(dashIndex + 1)..], min, max, names, out end))
                    {
                        error = $"has an invalid value in range \"{rangePart}\". Valid range is {min} to {max}.";
                        return false;
                    }

                    if (start > end)
                    {
                        error = $"range \"{rangePart}\" starts after it ends. Use ascending bounds such as \"{end}-{start}\".";
                        return false;
                    }
                }
                else
                {
                    if (!TryParseValue(rangePart, min, max, names, out start))
                    {
                        error = $"has an invalid value \"{rangePart}\". Valid range is {min} to {max}.";
                        return false;
                    }

                    end = slashIndex >= 0 ? max : start;
                }
            }

            for (var v = start; v <= end; v += step)
            {
                var bit = foldSevenToZero && v == 7 ? 0 : v;
                mask |= 1UL << bit;
            }
        }

        if (mask == 0)
        {
            error = "must select at least one value.";
            return false;
        }

        return true;
    }

    private static bool TryParseValue(
        string token,
        int min,
        int max,
        FrozenDictionary<string, int>? names,
        out int value)
    {
        if (names is not null && names.TryGetValue(token, out value))
        {
            return true;
        }

        if (int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value >= min && value <= max)
        {
            return true;
        }

        value = 0;
        return false;
    }
}
