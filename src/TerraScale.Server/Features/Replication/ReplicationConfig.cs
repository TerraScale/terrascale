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

    public TimeSpan ActiveRetention { get; init; } = DefaultActiveRetention;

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
        SweepTempDirectory(tempDirectory);

        return new ReplicationConfig(
            config.Node,
            config.Region,
            config.PublicUrl.TrimEnd('/'),
            peersFile,
            peersEnv,
            SHA256.HashData(Encoding.UTF8.GetBytes(secret)),
            secret,
            interval,
            TimeSpan.FromSeconds(3),
            256,
            500,
            tempDirectory,
            ReadPositiveLong("TS_REPLICATION_MAX_SNAPSHOT_BYTES", DefaultMaxSnapshotBytes),
            ReadPositiveLong("TS_REPLICATION_MAX_BLOB_BYTES", DefaultMaxBlobBytes),
            TimeSpan.FromSeconds(15),
            TimeSpan.FromMinutes(30),
            TimeSpan.FromSeconds(30))
        {
            ActiveRetention = TimeSpan.FromSeconds(ReadPositiveLong("TS_REPLICATION_ACTIVE_RETENTION_SECONDS", (long)DefaultActiveRetention.TotalSeconds)),
        };
    }

    public static string DerivePeerSecret(byte[] masterKey) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(masterKey, "terrascale:peer-secret:v1"u8));

    private static void SweepTempDirectory(string tempDirectory)
    {
        foreach (var stale in Directory.EnumerateFiles(tempDirectory, "*", SearchOption.TopDirectoryOnly))
        {
            try
            {
                File.Delete(stale);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"replication: could not remove stale temp file '{stale}': {ex.Message}");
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
