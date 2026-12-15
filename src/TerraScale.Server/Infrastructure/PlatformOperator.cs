using System.Globalization;
using System.Text.Json;

namespace TerraScale.Server.Infrastructure;

internal static class PlatformOperator
{
    private const string MaintenanceRun = "TS_PLATFORM_MAINTENANCE_RUN";
    private const string MigrationRoot = "TS_PLATFORM_MIGRATION_ROOT";

    internal static async Task ServeMaintenanceAsync()
    {
        if (!ValidRun(Environment.GetEnvironmentVariable(MaintenanceRun))
            || !Directory.Exists(Environment.GetEnvironmentVariable(MigrationRoot)))
        {
            await Console.Error.WriteLineAsync("Maintenance requires a run identifier and mounted migration storage.");
            Environment.ExitCode = 64;
            return;
        }

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls(ServerConfig.ReadListeners().Urls);
        await using var host = builder.Build();
        host.Run(static async context =>
        {
            var response = context.Response;
            response.Headers.CacheControl = "no-store";
            response.Headers["X-Request-ID"] = context.TraceIdentifier;
            if (context.Request.Path == "/platform-maintenance/ready" && HttpMethods.IsGet(context.Request.Method))
            {
                response.StatusCode = StatusCodes.Status200OK;
                await response.WriteAsync("maintenance", context.RequestAborted);
                return;
            }

            response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            response.Headers.RetryAfter = "30";
            await response.WriteAsJsonAsync(new { code = "platform_maintenance", message = "TerraScale is undergoing maintenance. Please retry shortly." }, ServerJson.Options, context.RequestAborted);
        });
        await host.RunAsync();
    }

    internal static async Task<int> ExecuteAsync(string[] command)
    {
        var node = Environment.GetEnvironmentVariable("TS_NODE");
        var data = Environment.GetEnvironmentVariable("TS_DATA_DIR");
        var root = Environment.GetEnvironmentVariable(MigrationRoot);
        if (string.IsNullOrWhiteSpace(node) || string.IsNullOrWhiteSpace(data)
            || !File.Exists(Path.Combine(data, "dbs", "_system.db")))
        {
            return await RefuseAsync("Expected a configured node with an existing system database.");
        }

        if (command is ["dashboard-prepare" or "dashboard-check"] or ["dashboard-retire", _])
        {
            return await Features.DashboardPreferences.DashboardMigrationWorker.RequestAsync(data, command);
        }

        var readOnly = command is ["inspect"] or ["layout"] or ["personal"];
        if (!readOnly && (command.Length != 3 || !ValidRun(command[1]) || !Directory.Exists(root)))
        {
            return await RefuseAsync("Use platform-migration inspect, personal, layout or <step> <run> <legacy-epoch> with a mounted migration directory.");
        }

        long epoch = 0;
        if (!readOnly && !long.TryParse(command[2], NumberStyles.None, CultureInfo.InvariantCulture, out epoch))
        {
            return await RefuseAsync("An explicit non-negative legacy restore epoch is required.");
        }

        var step = command[0];
        var run = readOnly ? "inspect" : command[1];
        var options = new PlatformMigrationOptions(
            data,
            Path.Combine(root ?? "/platform-migration", run),
            node,
            PlatformMigrationOptions.DefaultBatchSize,
            PlatformMigrationOptions.DefaultQuietWindow,
            readOnly ? null : epoch);
        if (!readOnly && step is not ("rehearse" or "status" or "preflight")
            && !string.Equals(Environment.GetEnvironmentVariable(MaintenanceRun), run, StringComparison.Ordinal))
        {
            return await RefuseAsync("This operation requires the active maintenance run.");
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(110));
        var ct = timeout.Token;
        if (step == "rehearse")
        {
            var saved = await RunAsync(options, ["plan", "snapshot"], ct);
            if (saved != 0)
            {
                return saved;
            }

            var copy = options with
            {
                DataDirectory = Path.Combine(options.RunDirectory, "rehearsal"),
                RunDirectory = Path.Combine(options.RunDirectory, "proof"),
                ExpectedSystemEpoch = epoch + 1,
            };
            return await RunAsync(copy, ["plan", "snapshot", "backfill", "fence", "verify", "cutover", "layout", "rollback", "release"], ct);
        }

        string[] steps = step switch
        {
            "prepare" => ["plan", "snapshot", "backfill"],
            "seal" => ["preflight", "fence", "verify"],
            "install" => ["cutover", "layout"],
            string single => [single],
        };
        return await RunAsync(options, steps, ct);
    }

    private static async Task<int> RunAsync(PlatformMigrationOptions options, string[] steps, CancellationToken cancellationToken)
    {
        foreach (var step in steps)
        {
            await using var migrator = new PlatformMigrator(options, TimeProvider.System);
            MigrationOutcome outcome = step switch
            {
                "inspect" => await migrator.InspectAsync(cancellationToken),
                "personal" => await migrator.InspectPersonalAsync(cancellationToken),
                "plan" => await migrator.PlanAsync(cancellationToken),
                "preflight" => await migrator.PreflightAsync(cancellationToken),
                "snapshot" => await migrator.SnapshotAsync(cancellationToken),
                "backfill" => await migrator.BackfillAsync(cancellationToken),
                "catchup" => await migrator.CatchUpAsync(cancellationToken),
                "fence" => migrator.Fence(),
                "verify" => await migrator.VerifyAsync(cancellationToken),
                "cutover" => await migrator.CutoverAsync(cancellationToken),
                "rollback" => await migrator.RollbackAsync(cancellationToken),
                "release" => migrator.Release(),
                "status" => migrator.Status(),
                "layout" => await migrator.LayoutAsync(cancellationToken),
                string unknown => new MigrationFailed(unknown, "Unknown platform migration command."),
            };
            var status = outcome switch
            {
                MigrationReport report => WriteReport(report, null, report.Passed ? 0 : 2),
                MigrationRefused refused => WriteReport(refused.Report, refused.Reason, 2),
                MigrationFailed failure => WriteFailure(failure),
            };
            if (status != 0)
            {
                return status;
            }
        }

        return 0;
    }

    private static int WriteReport(MigrationReport report, string? refusal, int status)
    {
        var output = new
        {
            report.Step,
            report.Phase,
            report.RunId,
            Passed = status == 0,
            Refusal = refusal,
            report.Checks,
            Comparisons = report.Comparisons.Select(static row => new { row.Collection, row.SourceDb, row.SourceDocuments, row.Digest, row.Matches }),
        };
        Console.WriteLine(JsonSerializer.Serialize(output, ServerJson.Options));
        return status;
    }

    private static int WriteFailure(MigrationFailed failure)
    {
        Console.WriteLine(JsonSerializer.Serialize(new { failure.Step, Passed = false, failure.Detail }, ServerJson.Options));
        return 3;
    }

    private static bool ValidRun(string? run) =>
        run is { Length: >= 1 and <= 64 } && run.All(static c => char.IsAsciiLetterOrDigit(c) || c == '-');

    private static async Task<int> RefuseAsync(string message)
    {
        await Console.Error.WriteLineAsync(message);
        return 64;
    }
}
