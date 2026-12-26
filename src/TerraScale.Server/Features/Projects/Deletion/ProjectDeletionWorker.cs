using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Projects.Transfers;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Deletion;

public sealed partial class ProjectDeletionWorker : BackgroundService
{
    public const string HoldFileVariable = "TS_PROJECT_DELETION_HOLD_FILE";
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan FailurePause = TimeSpan.FromSeconds(2);

    private readonly SystemStore _systemStore;
    private readonly ProjectAuthority _authority;
    private readonly TimeProvider _time;
    private readonly ILogger<ProjectDeletionWorker> _logger;
    private readonly string? _holdFile;
    private readonly IDisposable _local;
    private readonly IDisposable _remote;
    private readonly CoalescingSignal _marked = new(singleReader: true);

    public ProjectDeletionWorker(
        SystemStore systemStore,
        ProjectAuthority authority,
        DocumentEngine engine,
        ServerConfig config,
        TimeProvider time,
        ILogger<ProjectDeletionWorker> logger)
    {
        ArgumentNullException.ThrowIfNull(config);
        _systemStore = systemStore;
        _authority = authority;
        _time = time;
        _logger = logger;
        _holdFile = config.IsLocalDev && Environment.GetEnvironmentVariable(HoldFileVariable)?.Trim() is { Length: > 0 } holdPath
            ? Path.GetFullPath(holdPath)
            : null;
        _local = engine.AddLocalCommitListener(Changed);
        _remote = engine.AddRemoteApplyListener(Changed);
    }

    public override void Dispose()
    {
        _local.Dispose();
        _remote.Dispose();
        base.Dispose();
    }

    private void Changed(CommittedOpBatch batch)
    {
        if (batch.DatabaseKey == SystemStore.SystemDb && batch.Entries.Any(static entry => entry.Collection == SystemStore.ProjectsCol))
        {
            _marked.Set();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                _marked.Drain();
                if (!await RunRoundAsync(stoppingToken))
                {
                    await Task.Delay(FailurePause, _time, stoppingToken);
                }

                await WaitAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async ValueTask WaitAsync(CancellationToken stoppingToken)
    {
        using var due = new CancellationTokenSource(Interval, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, due.Token);
        try
        {
            await _marked.WaitForSignalAsync(linked.Token);
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async ValueTask<bool> RunRoundAsync(CancellationToken cancellationToken)
    {
        if (_holdFile is { } hold && File.Exists(hold))
        {
            return true;
        }

        var succeeded = true;
        try
        {
            switch (await _systemStore.ListPendingProjectDeletionsAsync(cancellationToken))
            {
                case IReadOnlyList<string> pending when pending.Count > 0 && _authority.IsLocalAuthority:
                    foreach (var projectId in pending)
                    {
                        succeeded &= await PurgeAsync(projectId, cancellationToken);
                    }

                    break;
                case IReadOnlyList<string>:
                    break;
                case SystemStorageError s:
                    succeeded = false;
                    LogListFailed(_logger, s.Message);
                    break;
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            succeeded = false;
            LogRoundFault(_logger, error.GetType().Name);
        }

        return succeeded;
    }

    private async ValueTask<bool> PurgeAsync(string projectId, CancellationToken cancellationToken)
    {
        var started = _time.GetTimestamp();
        try
        {
            switch (await _systemStore.PurgeDeletedProjectAsync(projectId, cancellationToken))
            {
                case bool:
                case SystemNotFound:
                    var elapsedMs = (long)_time.GetElapsedTime(started).TotalMilliseconds;
                    LogPurged(_logger, projectId, elapsedMs);
                    return true;
                case SystemConflict conflict:
                    LogPurgeFailed(_logger, projectId, conflict.Message);
                    return false;
                case SystemBusy busy:
                    LogPurgeFailed(_logger, projectId, busy.Message);
                    return false;
                case SystemStorageError s:
                    LogPurgeFailed(_logger, projectId, s.Message);
                    return false;
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            LogPurgeFailed(_logger, projectId, error.GetType().Name);
        }

        return false;
    }

    [LoggerMessage(EventId = 8385, Level = LogLevel.Information, Message = "Removed the data of deleted project {ProjectId} in {ElapsedMs} ms")]
    private static partial void LogPurged(ILogger logger, string projectId, long elapsedMs);

    [LoggerMessage(EventId = 8386, Level = LogLevel.Warning, Message = "Could not yet remove deleted project {ProjectId}, trying again later: {Reason}")]
    private static partial void LogPurgeFailed(ILogger logger, string projectId, string reason);

    [LoggerMessage(EventId = 8387, Level = LogLevel.Warning, Message = "Could not list the projects waiting for deletion: {Reason}")]
    private static partial void LogListFailed(ILogger logger, string reason);

    [LoggerMessage(EventId = 8388, Level = LogLevel.Warning, Message = "Project deletion round failed with {Fault}")]
    private static partial void LogRoundFault(ILogger logger, string fault);
}
