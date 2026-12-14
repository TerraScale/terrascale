using System.Globalization;
using System.Text.Json;
using TerraScale.PlatformMigration;
using TerraScale.Server.Infrastructure;

var parsed = CommandLine.Parse(args);
if (parsed is null)
{
    await Console.Error.WriteLineAsync(CommandLine.Usage);
    return 64;
}

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    cancellation.Cancel();
};

var time = TimeProvider.System;
var token = cancellation.Token;
if (parsed.Command is "seed" or "mutate" or "mutate-split" or "orphan-split" or "tamper")
{
    var synthetic = await SyntheticData.RunAsync(parsed, time, token);
    await Console.Out.WriteLineAsync(synthetic.Message);
    return synthetic.ExitCode;
}

await using var migrator = new PlatformMigrator(
    new PlatformMigrationOptions(parsed.Data, parsed.Run, parsed.Node, parsed.Batch, parsed.Quiet),
    time);
MigrationOutcome outcome = parsed.Command switch
{
    "plan" => await migrator.PlanAsync(token),
    "preflight" => await migrator.PreflightAsync(token),
    "snapshot" => await migrator.SnapshotAsync(token),
    "backfill" => await migrator.BackfillAsync(token),
    "catchup" => await migrator.CatchUpAsync(token),
    "fence" => migrator.Fence(),
    "verify" => await migrator.VerifyAsync(token),
    "cutover" => await migrator.CutoverAsync(token),
    "rollback" => await migrator.RollbackAsync(token),
    "release" => migrator.Release(),
    "status" => migrator.Status(),
    "layout" => await migrator.LayoutAsync(token),
    var unknown => new MigrationFailed(unknown, CommandLine.Usage),
};

var printed = outcome switch
{
    MigrationReport report => (Json: JsonSerializer.Serialize(report, CommandLine.Pretty), Exit: report.Passed ? 0 : 2, Error: (string?)null),
    MigrationRefused refused => (Json: JsonSerializer.Serialize(refused.Report, CommandLine.Pretty), Exit: 2, Error: $"refused: {refused.Reason}"),
    MigrationFailed failed => (Json: string.Empty, Exit: 3, Error: $"failed during {failed.Step}: {failed.Detail}"),
};
if (printed.Json.Length > 0)
{
    await Console.Out.WriteLineAsync(printed.Json);
}

if (printed.Error is not null)
{
    await Console.Error.WriteLineAsync(printed.Error);
}

return printed.Exit;

namespace TerraScale.PlatformMigration
{
    internal sealed record Arguments(string Command, string Data, string Run, string Node, int Batch, TimeSpan Quiet, int Users);

    internal static class CommandLine
    {
        public const string Usage =
            "usage: ts-platform-migration <plan|preflight|snapshot|backfill|catchup|fence|verify|cutover|rollback|release|status|layout> "
            + "--data <data dir> --run <run dir> --node <node id> [--batch 200] [--quiet-seconds 5]\n"
            + "       ts-platform-migration <seed|mutate|mutate-split|orphan-split> --data <disposable dir> --node <node id> [--users 40]\n"
            + "       ts-platform-migration tamper --data <disposable dir> --run <run dir> --node <node id>";

        public static readonly JsonSerializerOptions Pretty = new(ServerJson.Options) { WriteIndented = true };

        public static Arguments? Parse(string[] args)
        {
            if (args.Length == 0 || args.Length % 2 == 0)
            {
                return null;
            }

            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var index = 1; index < args.Length; index += 2)
            {
                if (!args[index].StartsWith("--", StringComparison.Ordinal))
                {
                    return null;
                }

                values[args[index][2..]] = args[index + 1];
            }

            var data = values.GetValueOrDefault("data");
            var node = values.GetValueOrDefault("node");
            if (string.IsNullOrWhiteSpace(data) || string.IsNullOrWhiteSpace(node))
            {
                return null;
            }

            var run = values.GetValueOrDefault("run") ?? string.Empty;
            if (run.Length == 0 && args[0] is not ("seed" or "mutate" or "mutate-split" or "orphan-split"))
            {
                return null;
            }

            return new Arguments(
                args[0],
                data,
                run,
                node,
                Number(values, "batch", PlatformMigrationOptions.DefaultBatchSize),
                values.ContainsKey("quiet-seconds")
                    ? TimeSpan.FromSeconds(Number(values, "quiet-seconds", 5))
                    : PlatformMigrationOptions.DefaultQuietWindow,
                Number(values, "users", 40));
        }

        private static int Number(Dictionary<string, string> values, string name, int fallback) =>
            values.TryGetValue(name, out var raw) && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0
                ? parsed
                : fallback;
    }
}
