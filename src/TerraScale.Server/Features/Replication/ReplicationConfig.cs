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
    string TempDirectory)
{
    public const int MinimumIntervalMilliseconds = 200;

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
            tempDirectory);
    }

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

        return Convert.ToHexStringLower(config.MasterKey);
    }
}
