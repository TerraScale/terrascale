using System.Collections.Concurrent;
using System.Globalization;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const string CleanStopSuffix = ".clean";

    private static readonly TimeSpan IntegrityCheckMaxAge = TimeSpan.FromDays(7);

    private readonly ConcurrentDictionary<string, DateTimeOffset> _integrityCheckedAt = new(StringComparer.Ordinal);

    private DateTimeOffset? TakeCleanStop(string path)
    {
        var record = path + CleanStopSuffix;
        try
        {
            if (!File.Exists(record))
            {
                return null;
            }

            var fields = File.ReadAllText(record).Split('|');
            File.Delete(record);
            if (fields is not [var state, var stamp]
                || !long.TryParse(stamp, NumberStyles.None, CultureInfo.InvariantCulture, out var checkedMs)
                || !string.Equals(state, DescribeStopped(path), StringComparison.Ordinal))
            {
                return null;
            }

            var age = timeProvider.GetUtcNow().ToUnixTimeMilliseconds() - checkedMs;
            return age >= 0 && age < IntegrityCheckMaxAge.TotalMilliseconds ? DateTimeOffset.FromUnixTimeMilliseconds(checkedMs) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void RecordCleanStops()
    {
        foreach (var (path, checkedAt) in _integrityCheckedAt)
        {
            try
            {
                if (DescribeStopped(path) is { } state)
                {
                    File.WriteAllText(path + CleanStopSuffix, string.Create(CultureInfo.InvariantCulture, $"{state}|{checkedAt.ToUnixTimeMilliseconds()}"));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
        }
    }

    private static string? DescribeStopped(string path)
    {
        var file = new FileInfo(path);
        var wal = new FileInfo(path + "-wal");
        return file.Exists && (!wal.Exists || wal.Length == 0)
            ? string.Create(CultureInfo.InvariantCulture, $"{file.Length}-{file.LastWriteTimeUtc.Ticks}")
            : null;
    }
}
