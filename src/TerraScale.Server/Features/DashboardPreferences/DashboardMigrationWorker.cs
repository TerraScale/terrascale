using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.DashboardPreferences;

internal sealed record DashboardMigrationReport(
    bool Passed,
    string Status,
    int Projects = 0,
    int Views = 0,
    int Defaults = 0,
    string? Digest = null);

internal sealed partial class DashboardMigrationWorker(
    DashboardPreferencesStore store,
    ServerConfig config,
    ILogger<DashboardMigrationWorker> logger) : BackgroundService
{
    [LoggerMessage(Level = LogLevel.Error, Message = "Dashboard migration request failed")]
    private static partial void LogMigrationFailure(ILogger logger, Exception error);

    private const PipeOptions Options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;

    private static string Name(string directory) =>
        "ts-dashboard-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(directory))))[..24];

    internal static async Task<int> RequestAsync(string directory, string[] command)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(110));
        try
        {
            using var pipe = new NamedPipeClientStream(".", Name(directory), PipeDirection.InOut, Options);
            await pipe.ConnectAsync(3000, timeout.Token);
            using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, leaveOpen: true);
            await writer.WriteLineAsync(string.Join(' ', command));
            var response = await reader.ReadLineAsync(timeout.Token);
            if (response is not null)
            {
                using var parsed = JsonDocument.Parse(response);
                await Console.Out.WriteLineAsync(response);
                return parsed.RootElement.GetProperty("passed").GetBoolean() ? 0 : 2;
            }
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or TimeoutException)
        {
            await Console.Error.WriteLineAsync("Dashboard maintenance did not respond. Check the local server and layout.");
        }

        return 3;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (store.Legacy && !stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(Name(config.DataDirectory), PipeDirection.InOut, 1, PipeTransmissionMode.Byte, Options);
                await pipe.WaitForConnectionAsync(stoppingToken);
                using var reader = new StreamReader(pipe, leaveOpen: true);
                using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(105));
                var request = await reader.ReadLineAsync(timeout.Token);
                var result = await store.MigrateDashboardAsync(config.DataDirectory, (request ?? "").Split(' '), timeout.Token);
                await writer.WriteLineAsync(JsonSerializer.Serialize(result, ServerJson.Options));
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error)
            {
                LogMigrationFailure(logger, error);
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
        }
    }
}
