using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;
using TerraScale.Storage;

namespace TerraScale.Server.Features.Health;

public sealed record ReadyDegradation(string Component, string Code, DateTimeOffset CheckedAt);

public readonly record struct ReadyOk(string Region, string Node, IReadOnlyList<ReadyDegradation> Degraded);

public readonly record struct ReadyStopping;

public readonly record struct ReadyInitialSync;

public readonly record struct ReadyWarming;

public readonly record struct ReadySystemUnavailable(string Reason);

public readonly record struct ReadyDiskLow(long AvailableBytes, long RequiredBytes);

public readonly record struct ReadyIssuerConflict;

public readonly record struct ReadyRetiring;

public readonly union ReadyResult(ReadyOk, ReadyStopping, ReadyInitialSync, ReadyWarming, ReadySystemUnavailable, ReadyDiskLow, ReadyIssuerConflict, ReadyRetiring);

public readonly record struct DiskSpace(long AvailableBytes, long TotalBytes);

public sealed partial class ReadinessProbe(
    ServerConfig config,
    DocumentEngine engine,
    IHostApplicationLifetime lifetime,
    ILogger<ReadinessProbe> logger,
    TimeProvider timeProvider,
    AuthLedger authLedger,
    StartupWarmup warmup,
    PlatformBootstrap platformBootstrap,
    ObjectStoreHealthProbe? objectStorage = null,
    ReplicationCoordinator? replication = null)
{
    public const long MinFreeBytes = 50L * 1024 * 1024;

    public const string ProbeFileName = ".ready-probe";

    public const string ObjectStorageComponent = "object_storage";

    public const string ReplicationComponent = "replication";

    private static readonly TimeSpan WritableCacheWindow = TimeSpan.FromSeconds(1);

    private readonly Lock _writableGate = new();

    private readonly Lock _objectStorageGate = new();

    private long _writableUntilTimestamp;

    private Task? _objectStorageRefresh;

    public async ValueTask<ReadyResult> CheckAsync(CancellationToken cancellationToken)
    {
        if (lifetime.ApplicationStopping.IsCancellationRequested)
        {
            return new ReadyStopping();
        }

        if (engine.LocalWritesSealed)
        {
            return new ReadyRetiring();
        }

        if (replication is { InitialSyncComplete: false })
        {
            return new ReadyInitialSync();
        }

        if (!warmup.Complete || !platformBootstrap.Complete)
        {
            return new ReadyWarming();
        }

        if (PlatformMigrationFence.IsFenced(config.DataDirectory))
        {
            return new ReadySystemUnavailable("platform_migration_fenced");
        }

        if (!File.Exists(engine.ResolveDatabasePath(SystemStore.SystemDb)))
        {
            LogSystemUnavailable(logger, "The system database file is missing or inaccessible.");
            return new ReadySystemUnavailable("system_unreadable");
        }

        var read = await engine.GetDocumentAsync(
            SystemStore.SystemDb,
            SystemStore.ProjectsCol,
            PlatformIdentity.ProjectId,
            cancellationToken: cancellationToken);
        var error = read switch
        {
            StoredDocument => null,
            DocumentNotFound => null,
            CollectionNotFound => "The system projects collection is missing.",
            EngineValidationFailure invalid => invalid.Message,
            StorageFailure failure => failure.Detail,
        };
        if (error is not null)
        {
            LogSystemUnavailable(logger, error);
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

        if (authLedger.IssuerBlocksReadiness)
        {
            return new ReadyIssuerConflict();
        }

        var degraded = ObjectStorageDegradation();
        if (replication is { StalledCatchUps: > 0 })
        {
            degraded = [.. degraded, new ReadyDegradation(ReplicationComponent, "databases_not_catching_up", timeProvider.GetUtcNow())];
        }

        if (lifetime.ApplicationStopping.IsCancellationRequested)
        {
            return new ReadyStopping();
        }

        return new ReadyOk(config.Region, config.Node, degraded);
    }

    private IReadOnlyList<ReadyDegradation> ObjectStorageDegradation()
    {
        if (objectStorage is not { IsEnabled: true } probe)
        {
            return [];
        }

        RefreshObjectStorage(probe);
        return probe.Last switch
        {
            null => [],
            { } last => last switch
            {
                StorageProbeDisabled => [],
                StorageProbeHealthy => [],
                StorageProbeUnhealthy unhealthy => [new ReadyDegradation(ObjectStorageComponent, unhealthy.Code, unhealthy.CheckedAt)],
            },
        };
    }

    private void RefreshObjectStorage(ObjectStoreHealthProbe probe)
    {
        lock (_objectStorageGate)
        {
            if (_objectStorageRefresh is { IsCompleted: false })
            {
                return;
            }

            _objectStorageRefresh = RefreshObjectStorageAsync(probe);
        }
    }

    private async Task RefreshObjectStorageAsync(ObjectStoreHealthProbe probe)
    {
        try
        {
            await probe.CheckAsync(lifetime.ApplicationStopping);
        }
        catch (OperationCanceledException) when (lifetime.ApplicationStopping.IsCancellationRequested)
        {
        }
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
