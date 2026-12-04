using System.Globalization;

namespace TerraScale.Server.Features.Backups;

public sealed record BackupConfig(string Directory, long MaxBytes)
{
    public const long DefaultMaxBytes = 2L * 1024 * 1024 * 1024;

    public const long MinMaxBytes = 1024;

    public string WorkDirectory => Path.Combine(Directory, ".work");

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
        return new BackupConfig(directory, maxBytes);
    }
}
