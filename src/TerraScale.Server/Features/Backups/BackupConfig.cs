using System.Globalization;

namespace TerraScale.Server.Features.Backups;

public sealed record BackupConfig(string Directory, long MaxBytes)
{
    public const long DefaultMaxBytes = 2L * 1024 * 1024 * 1024;

    public const long MinMaxBytes = 1024;

    public const int DefaultMaxPerDatabase = 20;

    public const int DefaultScheduleIntervalHours = 24;

    public const int DefaultRetentionCount = 7;

    public const int DefaultRetentionDays = 30;

    public string WorkDirectory => Path.Combine(Directory, ".work");

    public int MaxPerDatabase { get; init; } = DefaultMaxPerDatabase;

    public bool ScheduleEnabled { get; init; }

    public TimeSpan ScheduleInterval { get; init; } = TimeSpan.FromHours(DefaultScheduleIntervalHours);

    public int RetentionCount { get; init; } = DefaultRetentionCount;

    public int RetentionDays { get; init; } = DefaultRetentionDays;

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
        return new BackupConfig(directory, maxBytes)
        {
            MaxPerDatabase = ReadInt("TS_BACKUPS_MAX_PER_DB", DefaultMaxPerDatabase, 1, 1000),
            ScheduleEnabled = ReadBool("TS_BACKUPS_SCHEDULE_ENABLED"),
            ScheduleInterval = TimeSpan.FromHours(ReadInt("TS_BACKUPS_INTERVAL_HOURS", DefaultScheduleIntervalHours, 1, 24 * 30)),
            RetentionCount = ReadInt("TS_BACKUPS_RETENTION_COUNT", DefaultRetentionCount, 1, 1000),
            RetentionDays = ReadInt("TS_BACKUPS_RETENTION_DAYS", DefaultRetentionDays, 0, 3650),
        };
    }

    private static int ReadInt(string name, int fallback, int min, int max) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? Math.Clamp(value, min, max)
            : fallback;

    private static bool ReadBool(string name) =>
        Environment.GetEnvironmentVariable(name)?.Trim().ToUpperInvariant() is "1" or "TRUE" or "YES" or "ON";
}
