using TerraScale.Server.Features.DashboardPreferences;

namespace TerraScale.Server.Infrastructure;

internal static class PlatformOperator
{
    internal static async Task<int> ExecuteAsync(string[] command)
    {
        var node = Environment.GetEnvironmentVariable("TS_NODE");
        var data = Environment.GetEnvironmentVariable("TS_DATA_DIR");
        if (string.IsNullOrWhiteSpace(node) || string.IsNullOrWhiteSpace(data)
            || !File.Exists(Path.Combine(data, "dbs", "_system.db")))
        {
            return await RefuseAsync("Expected a configured node with an existing system database.");
        }

        return command is ["dashboard-prepare" or "dashboard-check"] or ["dashboard-retire", _]
            ? await DashboardMigrationWorker.RequestAsync(data, command)
            : await RefuseAsync(
                "Use platform-migration dashboard-prepare, dashboard-check or dashboard-retire <digest>. "
                + $"Moving an older platform layout needs {PlatformMigrationLayout.LastMigrationRevision}.");
    }

    private static async Task<int> RefuseAsync(string message)
    {
        await Console.Error.WriteLineAsync(message);
        return 64;
    }
}
