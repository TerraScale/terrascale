using System.Globalization;
using TerraScale.Server.Infrastructure.ObjectStorage;

namespace TerraScale.Server.Features.Tiering;

public sealed record TieredStorageConfig(
    bool Enabled,
    long HotMaxBytes,
    TimeSpan IdleAfter,
    TimeSpan ScanInterval,
    bool BlobEnabled,
    TimeSpan BlobIdleAfter,
    long MaxSnapshotBytes)
{
    public const long DefaultHotMaxBytes = 10L * 1024 * 1024 * 1024;

    public const int DefaultIdleSeconds = 1800;

    public const int MinIdleSeconds = 5;

    public const int DefaultScanIntervalSeconds = 60;

    public const int MinScanIntervalSeconds = 1;

    public const int DefaultBlobIdleSeconds = 3600;

    public const long DefaultMaxSnapshotBytes = 64L * 1024 * 1024 * 1024;

    public const int DefaultMaxLivePinnedDatabasesPerProject = 16;

    public int MaxLivePinnedDatabasesPerProject { get; init; } = DefaultMaxLivePinnedDatabasesPerProject;

    public static TieredStorageConfig Disabled { get; } = new(
        false,
        DefaultHotMaxBytes,
        TimeSpan.FromSeconds(DefaultIdleSeconds),
        TimeSpan.FromSeconds(DefaultScanIntervalSeconds),
        false,
        TimeSpan.FromSeconds(DefaultBlobIdleSeconds),
        DefaultMaxSnapshotBytes);

    public static TieredStorageConfig FromEnvironment(S3Config s3)
    {
        ArgumentNullException.ThrowIfNull(s3);
        var requested = ParseBool(Read("TS_TIERED_ENABLED"), s3.IsEnabled);
        var enabled = requested && s3.IsEnabled;
        var hotMax = ParseLong(Read("TS_TIERED_HOT_MAX_BYTES"), DefaultHotMaxBytes, 1);
        var idle = ParseLong(Read("TS_TIERED_IDLE_SECONDS"), DefaultIdleSeconds, MinIdleSeconds);
        var scan = ParseLong(Read("TS_TIERED_SCAN_INTERVAL_SECONDS"), DefaultScanIntervalSeconds, MinScanIntervalSeconds);
        var blobEnabled = enabled && ParseBool(Read("TS_TIERED_BLOB_ENABLED"), false);
        var blobIdle = ParseLong(Read("TS_TIERED_BLOB_IDLE_SECONDS"), DefaultBlobIdleSeconds, MinIdleSeconds);
        var maxSnapshot = ParseLong(Read("TS_TIERED_MAX_SNAPSHOT_BYTES"), DefaultMaxSnapshotBytes, 1024);
        var maxLivePinned = ParseLong(Read("TS_LIVE_MAX_PINNED_DATABASES_PER_PROJECT"), DefaultMaxLivePinnedDatabasesPerProject, 0);
        return new TieredStorageConfig(
            enabled,
            hotMax,
            TimeSpan.FromSeconds(idle),
            TimeSpan.FromSeconds(scan),
            blobEnabled,
            TimeSpan.FromSeconds(blobIdle),
            maxSnapshot)
        {
            MaxLivePinnedDatabasesPerProject = (int)Math.Min(maxLivePinned, int.MaxValue),
        };
    }

    private static string Read(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value.Trim() : string.Empty;

    private static bool ParseBool(string raw, bool fallback)
    {
        var upper = raw.ToUpperInvariant();
        if (upper is "1" or "TRUE" or "YES" or "ON")
        {
            return true;
        }

        if (upper is "0" or "FALSE" or "NO" or "OFF")
        {
            return false;
        }

        return fallback;
    }

    private static long ParseLong(string raw, long fallback, long minimum) =>
        long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Max(parsed, minimum)
            : fallback;
}
