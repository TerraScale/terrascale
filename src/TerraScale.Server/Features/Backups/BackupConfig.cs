using System.Globalization;

namespace TerraScale.Server.Features.Backups;

public sealed record BackupConfig(string Directory, long MaxBytes)
{
    public const long DefaultMaxBytes = 2L * 1024 * 1024 * 1024;

    public const long MinMaxBytes = 1024;

    public const int DefaultMaxPerDatabase = 20;

    public const int DefaultScheduleIntervalHours = 24;

    public const int DefaultWeeklyScheduleIntervalHours = 24 * 7;

    public const int DefaultRetentionCount = 7;

    public const int DefaultRetentionDays = 30;

    public const int DefaultPaceMs = 250;

    public string WorkDirectory => Path.Combine(Directory, ".work");

    public int MaxPerDatabase { get; init; } = DefaultMaxPerDatabase;

    public bool ScheduleEnabled { get; init; }

    public TimeSpan ScheduleInterval { get; init; } = TimeSpan.FromHours(DefaultScheduleIntervalHours);

    public DayOfWeek? ScheduleDayOfWeek { get; init; }

    public int? ScheduleHourUtc { get; init; }

    public TimeSpan SchedulePaceDelay { get; init; } = TimeSpan.FromMilliseconds(DefaultPaceMs);

    public int RetentionCount { get; init; } = DefaultRetentionCount;

    public int RetentionDays { get; init; } = DefaultRetentionDays;

    public bool HasScheduleWindow => ScheduleDayOfWeek.HasValue || ScheduleHourUtc.HasValue;

    public static DateTimeOffset NextScheduledRunUtc(DateTimeOffset now, DayOfWeek? dayOfWeek, int? hourUtc)
    {
        var utc = now.ToUniversalTime();
        var targetHour = Math.Clamp(hourUtc ?? 0, 0, 23);
        if (dayOfWeek is { } targetDay)
        {
            var daysUntil = ((int)targetDay - (int)utc.DayOfWeek + 7) % 7;
            var candidate = new DateTimeOffset(utc.Date.AddDays(daysUntil), TimeSpan.Zero).AddHours(targetHour);
            return candidate <= utc ? candidate.AddDays(7) : candidate;
        }

        var daily = new DateTimeOffset(utc.Date, TimeSpan.Zero).AddHours(targetHour);
        return daily <= utc ? daily.AddDays(1) : daily;
    }

    public static BackupConfig FromEnvironment(ServerConfig serverConfig)
    {
        ArgumentNullException.ThrowIfNull(serverConfig);
        var directory = Environment.GetEnvironmentVariable("TS_BACKUPS_DIR") is { Length: > 0 } raw
            ? Path.GetFullPath(raw.Trim())
            : Path.Combine(serverConfig.DataDirectory, "backups");
        var maxBytes = long.TryParse(
            Environment.GetEnvironmentVariable("TS_BACKUPS_MAX_BYTES"),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var parsed)
            ? Math.Max(parsed, MinMaxBytes)
            : DefaultMaxBytes;
        var scheduleDay = ReadDayOfWeek("TS_BACKUPS_SCHEDULE_DAY");
        var scheduleHourUtc = ReadOptionalInt("TS_BACKUPS_SCHEDULE_HOUR_UTC", 0, 23);
        var defaultIntervalHours = scheduleDay.HasValue ? DefaultWeeklyScheduleIntervalHours : DefaultScheduleIntervalHours;
        return new BackupConfig(directory, maxBytes)
        {
            MaxPerDatabase = ReadInt("TS_BACKUPS_MAX_PER_DB", DefaultMaxPerDatabase, 1, 1000),
            ScheduleEnabled = ReadBool("TS_BACKUPS_SCHEDULE_ENABLED"),
            ScheduleInterval = TimeSpan.FromHours(ReadInt("TS_BACKUPS_INTERVAL_HOURS", defaultIntervalHours, 1, 24 * 30)),
            ScheduleDayOfWeek = scheduleDay,
            ScheduleHourUtc = scheduleHourUtc,
            SchedulePaceDelay = TimeSpan.FromMilliseconds(ReadInt("TS_BACKUPS_PACE_MS", DefaultPaceMs, 0, 60_000)),
            RetentionCount = ReadInt("TS_BACKUPS_RETENTION_COUNT", DefaultRetentionCount, 1, 1000),
            RetentionDays = ReadInt("TS_BACKUPS_RETENTION_DAYS", DefaultRetentionDays, 0, 3650),
        };
    }

    private static DayOfWeek? ReadDayOfWeek(string name)
    {
        var raw = Environment.GetEnvironmentVariable(name)?.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            return null;
        }

        if (Enum.TryParse<DayOfWeek>(raw, ignoreCase: true, out var day) && !int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
        {
            return day;
        }

        throw new InvalidOperationException($"{name} must be a day name (Sunday through Saturday), got '{raw}'.");
    }

    private static int? ReadOptionalInt(string name, int min, int max)
    {
        var raw = Environment.GetEnvironmentVariable(name)?.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            return null;
        }

        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= min && value <= max)
        {
            return value;
        }

        throw new InvalidOperationException($"{name} must be an integer between {min} and {max}, got '{raw}'.");
    }

    private static int ReadInt(string name, int fallback, int min, int max) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? Math.Clamp(value, min, max)
            : fallback;

    private static bool ReadBool(string name) =>
        Environment.GetEnvironmentVariable(name)?.Trim().ToUpperInvariant() is "1" or "TRUE" or "YES" or "ON";
}
