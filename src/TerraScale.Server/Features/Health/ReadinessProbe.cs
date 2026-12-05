using TerraScale.Engine;
using TerraScale.Engine.Schema;
using TerraScale.Server.Infrastructure;
using TerraScale.Server.Infrastructure.ObjectStorage;

namespace TerraScale.Server.Features.Health;

public readonly record struct ReadyOk(string Region, string Node);

public readonly record struct ReadyStopping;

public readonly record struct ReadySystemUnavailable(string Reason);

public readonly record struct ReadyDiskLow(long AvailableBytes, long RequiredBytes);

public readonly record struct ReadyObjectStorageUnavailable(int StatusCode, string Code);

public readonly union ReadyResult(ReadyOk, ReadyStopping, ReadySystemUnavailable, ReadyDiskLow, ReadyObjectStorageUnavailable);

public readonly record struct DiskSpace(long AvailableBytes, long TotalBytes);

public sealed partial class ReadinessProbe(
    ServerConfig config,
    DocumentEngine engine,
    IHostApplicationLifetime lifetime,
    ILogger<ReadinessProbe> logger,
    TimeProvider timeProvider,
    S3HealthProbe? objectStorage = null)
{
    public const long MinFreeBytes = 50L * 1024 * 1024;

    public const string ProbeFileName = ".ready-probe";

    private static readonly TimeSpan WritableCacheWindow = TimeSpan.FromSeconds(1);

    private readonly Lock _writableGate = new();

    private long _writableUntilTimestamp;

    public async ValueTask<ReadyResult> CheckAsync(CancellationToken cancellationToken)
    {
        if (lifetime.ApplicationStopping.IsCancellationRequested)
        {
            return new ReadyStopping();
        }

        var listed = await engine.ListCollectionsAsync(SystemStore.SystemDb, cancellationToken);
        if (listed is StorageFailure failure)
        {
            LogSystemUnavailable(logger, failure.Detail);
            return new ReadySystemUnavailable("system_unreadable");
        }

        if (!DataDirectoryWritable())
        {
            return new ReadySystemUnavailable("system_unwritable");
        }

        if (FreeSpace(config.DataDirectory) is { } disk && disk.AvailableBytes < MinFreeBytes)
        {
            return new ReadyDiskLow(disk.AvailableBytes, MinFreeBytes);
        }

        if (objectStorage is null)
        {
            return new ReadyOk(config.Region, config.Node);
        }

        var probed = await objectStorage.CheckAsync(cancellationToken);
        return probed switch
        {
            S3ProbeDisabled => new ReadyOk(config.Region, config.Node),
            S3ProbeHealthy => new ReadyOk(config.Region, config.Node),
            S3ProbeUnhealthy unhealthy => new ReadyObjectStorageUnavailable(unhealthy.StatusCode, unhealthy.Code),
        };
    }

    public static DiskSpace? FreeSpace(string directory)
    {
        try
        {
            var drive = new DriveInfo(Path.GetFullPath(directory));
            return new DiskSpace(drive.AvailableFreeSpace, drive.TotalSize);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private bool DataDirectoryWritable()
    {
        var now = timeProvider.GetTimestamp();
        lock (_writableGate)
        {
            if (_writableUntilTimestamp != 0 && now < _writableUntilTimestamp)
            {
                return true;
            }
        }

        if (!ProbeWrite())
        {
            return false;
        }

        var until = now + (long)(WritableCacheWindow.TotalSeconds * timeProvider.TimestampFrequency);
        lock (_writableGate)
        {
            _writableUntilTimestamp = Math.Max(_writableUntilTimestamp, until);
        }

        return true;
    }

    private bool ProbeWrite()
    {
        var path = Path.Combine(config.DataDirectory, $"{ProbeFileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.WriteThrough))
            {
                stream.WriteByte(1);
            }

            return true;
        }
        catch (IOException ex)
        {
            LogSystemUnavailable(logger, ex.Message);
            return false;
        }
        catch (UnauthorizedAccessException ex)
        {
            LogSystemUnavailable(logger, ex.Message);
            return false;
        }
        finally
        {
            DeleteQuietly(path);
        }
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [LoggerMessage(EventId = 7901, Level = LogLevel.Warning, Message = "Readiness check failed on the system store: {Detail}")]
    private static partial void LogSystemUnavailable(ILogger logger, string detail);
}
