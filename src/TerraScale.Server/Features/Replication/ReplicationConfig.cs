using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace TerraScale.Server.Features.Replication;

public sealed record ReplicationConfig(
    string NodeId,
    string Region,
    string PublicUrl,
    string? PeersFilePath,
    string? PeersEnvRaw,
    byte[] PeerSecretHash,
    string PeerSecretValue,
    TimeSpan AntiEntropyInterval,
    TimeSpan BookmarkWaitTimeout,
    int PullBatchSize,
    long SnapshotBootstrapThreshold,
    string TempDirectory,
    long MaxSnapshotBytes,
    long MaxBlobBytes,
    TimeSpan RpcTimeout,
    TimeSpan TransferTimeout,
    TimeSpan IdleReadTimeout)
{
    public const int MinimumIntervalMilliseconds = 200;

    public const long DefaultMaxSnapshotBytes = 2L * 1024 * 1024 * 1024;

    public const long DefaultMaxBlobBytes = 512L * 1024 * 1024;

    public static readonly TimeSpan DefaultActiveRetention = TimeSpan.FromHours(1);

    public const int MaxPullBatchSize = 1000;

    public TimeSpan ActiveRetention { get; init; } = DefaultActiveRetention;

    public TimeSpan StalledAfter { get; init; } = TimeSpan.FromMinutes(5);

    public string StateDirectory { get; init; } = string.Empty;

    public string DataDirectory { get; init; } = string.Empty;

    public IReadOnlyList<string> StartupWarnings { get; init; } = [];

    public static ReplicationConfig Load(ServerConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var peersFile = Environment.GetEnvironmentVariable("TS_PEERS_FILE") is { Length: > 0 } file
            ? Path.GetFullPath(file)
            : null;
        var peersEnv = Environment.GetEnvironmentVariable("TS_PEERS") is { Length: > 0 } raw ? raw : null;
        var secret = LoadSecret(config);
        var interval = int.TryParse(
            Environment.GetEnvironmentVariable("TS_REPLICATION_INTERVAL_MS"),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var parsedInterval) && parsedInterval >= MinimumIntervalMilliseconds
            ? TimeSpan.FromMilliseconds(parsedInterval)
            : TimeSpan.FromSeconds(2);

        var tempDirectory = Path.Combine(config.DataDirectory, ".replication-tmp");
        Directory.CreateDirectory(tempDirectory);
        var warnings = new List<string>();
        SweepTempDirectory(tempDirectory, warnings);
        var bookmarkWait = TimeSpan.FromMilliseconds(Math.Clamp(ReadPositiveLong("TS_REPLICATION_BOOKMARK_WAIT_MS", 3000), 50, 30_000));
        var pullBatch = (int)Math.Clamp(ReadPositiveLong("TS_REPLICATION_PULL_BATCH_SIZE", MaxPullBatchSize), 1, MaxPullBatchSize);
        var bootstrapThreshold = ReadPositiveLong("TS_REPLICATION_SNAPSHOT_BOOTSTRAP_THRESHOLD", 500);
        var rpcTimeout = TimeSpan.FromMilliseconds(Math.Clamp(ReadPositiveLong("TS_REPLICATION_RPC_TIMEOUT_MS", 15_000), 500, 300_000));

        return new ReplicationConfig(
            config.Node,
            config.Region,
            config.PublicUrl.TrimEnd('/'),
            peersFile,
            peersEnv,
            SHA256.HashData(Encoding.UTF8.GetBytes(secret)),
            secret,
            interval,
            bookmarkWait,
            pullBatch,
            bootstrapThreshold,
            tempDirectory,
            ReadPositiveLong("TS_REPLICATION_MAX_SNAPSHOT_BYTES", DefaultMaxSnapshotBytes),
            ReadPositiveLong("TS_REPLICATION_MAX_BLOB_BYTES", DefaultMaxBlobBytes),
            rpcTimeout,
            TimeSpan.FromMinutes(30),
            TimeSpan.FromSeconds(30))
        {
            ActiveRetention = TimeSpan.FromSeconds(ReadPositiveLong("TS_REPLICATION_ACTIVE_RETENTION_SECONDS", (long)DefaultActiveRetention.TotalSeconds)),
            StalledAfter = TimeSpan.FromSeconds(ReadPositiveLong("TS_REPLICATION_STALLED_AFTER_SECONDS", 300)),
            StateDirectory = Path.Combine(config.DataDirectory, "replication"),
            DataDirectory = config.DataDirectory,
            StartupWarnings = warnings,
        };
    }

    public static string DerivePeerSecret(byte[] masterKey) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(masterKey, "terrascale:peer-secret:v1"u8));

    private static void SweepTempDirectory(string tempDirectory, List<string> warnings)
    {
        foreach (var stale in Directory.EnumerateFiles(tempDirectory, "*", SearchOption.TopDirectoryOnly))
        {
            if (string.Equals(Path.GetFileName(stale), ReplicationChangeIndex.FenceFileName, StringComparison.Ordinal))
            {
                continue;
            }

            try
            {
                File.Delete(stale);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"Could not remove stale replication temp file '{stale}': {ex.Message}");
            }
        }
    }

    private static long ReadPositiveLong(string name, long fallback) =>
        long.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : fallback;

    private static string LoadSecret(ServerConfig config)
    {
        if (Environment.GetEnvironmentVariable("TS_PEER_SECRET") is { Length: > 0 } envSecret)
        {
            return envSecret.Trim();
        }

        if (Environment.GetEnvironmentVariable("TS_PEER_SECRET_FILE") is { Length: > 0 } secretFile)
        {
            if (!File.Exists(secretFile))
            {
                throw new InvalidOperationException($"TS_PEER_SECRET_FILE '{secretFile}' does not exist.");
            }

            var content = File.ReadAllText(secretFile).Trim();
            if (content.Length == 0)
            {
                throw new InvalidOperationException($"TS_PEER_SECRET_FILE '{secretFile}' is empty.");
            }

            return content;
        }

        return DerivePeerSecret(config.MasterKey);
    }
}
