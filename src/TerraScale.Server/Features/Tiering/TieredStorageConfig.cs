using System.Globalization;
using TerraScale.Storage;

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

    public const int DefaultMaxEvictionsPerPass = 32;

    public const long DefaultDepartedGraceSeconds = 7 * 24 * 3600;

    public const int DefaultEvictionConcurrency = 2;

    public int MaxLivePinnedDatabasesPerProject { get; init; } = DefaultMaxLivePinnedDatabasesPerProject;

    public int MaxEvictionsPerPass { get; init; } = DefaultMaxEvictionsPerPass;

    public int HotTargetPercent { get; init; } = 100;

    public bool DocumentIndexEnabled { get; init; }

    public TimeSpan DepartedGrace { get; init; } = TimeSpan.FromSeconds(DefaultDepartedGraceSeconds);

    public int EvictionConcurrency { get; init; } = DefaultEvictionConcurrency;

    public static TieredStorageConfig Disabled { get; } = new(
        false,
        DefaultHotMaxBytes,
        TimeSpan.FromSeconds(DefaultIdleSeconds),
        TimeSpan.FromSeconds(DefaultScanIntervalSeconds),
        false,
        TimeSpan.FromSeconds(DefaultBlobIdleSeconds),
        DefaultMaxSnapshotBytes);

    public static TieredStorageConfig FromEnvironment(StorageConfig storage)
    {
        ArgumentNullException.ThrowIfNull(storage);
        var requested = ParseBool(Read("TS_TIERED_ENABLED"), storage.IsEnabled);
        var enabled = requested && storage.IsEnabled;
        var hotMax = ParseLong(Read("TS_TIERED_HOT_MAX_BYTES"), DefaultHotMaxBytes, 1);
        var idle = ParseLong(Read("TS_TIERED_IDLE_SECONDS"), DefaultIdleSeconds, MinIdleSeconds);
        var scan = ParseLong(Read("TS_TIERED_SCAN_INTERVAL_SECONDS"), DefaultScanIntervalSeconds, MinScanIntervalSeconds);
        var blobEnabled = storage.IsEnabled && ParseBool(Read("TS_TIERED_BLOB_ENABLED"), true);
        var blobIdle = Math.Min(ParseLong(Read("TS_TIERED_BLOB_IDLE_SECONDS"), DefaultBlobIdleSeconds, MinIdleSeconds), int.MaxValue);
        var maxSnapshot = ParseLong(Read("TS_TIERED_MAX_SNAPSHOT_BYTES"), DefaultMaxSnapshotBytes, 1024);
        var maxLivePinned = ParseLong(Read("TS_LIVE_MAX_PINNED_DATABASES_PER_PROJECT"), DefaultMaxLivePinnedDatabasesPerProject, 0);
        var maxEvictionsPerPass = ParseLong(Read("TS_TIERED_MAX_EVICTIONS_PER_PASS"), DefaultMaxEvictionsPerPass, 1);
        var evictionConcurrency = ParseLong(Read("TS_TIERED_EVICTION_CONCURRENCY"), DefaultEvictionConcurrency, 1);
        var departedGrace = Math.Min(ParseLong(Read("TS_TIERED_DEPARTED_GRACE_SECONDS"), DefaultDepartedGraceSeconds, 1), int.MaxValue);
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
            MaxEvictionsPerPass = (int)Math.Clamp(maxEvictionsPerPass, 1, 1000),
            HotTargetPercent = (int)Math.Clamp(ParseLong(Read("TS_TIERED_HOT_TARGET_PERCENT"), 100, 50), 50, 100),
            DocumentIndexEnabled = enabled && ParseBool(Read("TS_TIERED_DOCUMENT_INDEX_ENABLED"), true),
            EvictionConcurrency = (int)Math.Clamp(evictionConcurrency, 1, 8),
            DepartedGrace = TimeSpan.FromSeconds(departedGrace),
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
