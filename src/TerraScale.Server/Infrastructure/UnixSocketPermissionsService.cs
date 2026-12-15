namespace TerraScale.Server.Infrastructure;

internal sealed partial class UnixSocketPermissionsService(
    IReadOnlyList<string> socketPaths,
    IHostApplicationLifetime lifetime,
    ILogger<UnixSocketPermissionsService> logger) : IHostedService, IDisposable
{
    private const UnixFileMode SocketMode =
        UnixFileMode.UserRead
        | UnixFileMode.UserWrite
        | UnixFileMode.GroupRead
        | UnixFileMode.GroupWrite
        | UnixFileMode.OtherRead
        | UnixFileMode.OtherWrite;

    private CancellationTokenRegistration _started;
    private CancellationTokenRegistration _stopped;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _started = lifetime.ApplicationStarted.Register(static state => ((UnixSocketPermissionsService)state!).ApplyPermissions(), this);
        _stopped = lifetime.ApplicationStopped.Register(static state => ((UnixSocketPermissionsService)state!).CleanupSockets(), this);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public void Dispose()
    {
        _started.Dispose();
        _stopped.Dispose();
    }

    private void ApplyPermissions()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        for (var i = 0; i < socketPaths.Count; i++)
        {
            var socketPath = socketPaths[i];
            if (!Path.Exists(socketPath))
            {
                continue;
            }

            try
            {
                File.SetUnixFileMode(socketPath, SocketMode);
            }
            catch (IOException exception)
            {
                LogChmodFailed(logger, socketPath, exception);
            }
            catch (UnauthorizedAccessException exception)
            {
                LogChmodFailed(logger, socketPath, exception);
            }
        }
    }

    private void CleanupSockets()
    {
        for (var i = 0; i < socketPaths.Count; i++)
        {
            var socketPath = socketPaths[i];
            try
            {
                if (Path.Exists(socketPath))
                {
                    File.Delete(socketPath);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    [LoggerMessage(EventId = 9010, Level = LogLevel.Warning, Message = "Failed to set permissions on Unix socket '{SocketPath}'")]
    private static partial void LogChmodFailed(ILogger logger, string socketPath, Exception exception);
}
