using System.Globalization;
using System.Text.Json;
using TerraScale.PlatformMigration;
using TerraScale.Server.Infrastructure;

var (parsed, parseError) = CommandLine.Parse(args);
if (parsed is null)
{
    if (!string.IsNullOrEmpty(parseError))
    {
        await Console.Error.WriteLineAsync($"error: {parseError}");
    }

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

        private static readonly string[] MigrationFlags = ["data", "run", "node", "batch", "quiet-seconds"];
        private static readonly string[] SeedFlags = ["data", "node", "users"];
        private static readonly string[] MutateFlags = ["data", "node"];
        private static readonly string[] TamperFlags = ["data", "run", "node"];

        public static (Arguments? Parsed, string? Error) Parse(string[] args)
        {
            if (args.Length == 0)
            {
                return (null, null);
            }

            var command = args[0];
            var (allowedFlags, requiresRun) = command switch
            {
                "plan" or "preflight" or "snapshot" or "backfill" or "catchup" or "fence" or "verify" or "cutover" or "rollback" or "release" or "status" or "layout" =>
                    (Allowed: MigrationFlags, RequiresRun: true),
                "seed" =>
                    (Allowed: SeedFlags, RequiresRun: false),
                "mutate" or "mutate-split" or "orphan-split" =>
                    (Allowed: MutateFlags, RequiresRun: false),
                "tamper" =>
                    (Allowed: TamperFlags, RequiresRun: true),
                _ => (Allowed: Array.Empty<string>(), RequiresRun: false),
            };
            if (allowedFlags.Length == 0)
            {
                return (null, $"unknown command '{command}'");
            }

            if (args.Length % 2 == 0)
            {
                return (null, "missing value for flag or unexpected positional argument");
            }

            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var index = 1; index < args.Length; index += 2)
            {
                var token = args[index];
                if (!token.StartsWith("--", StringComparison.Ordinal) || token.Length <= 2)
                {
                    return (null, $"expected --flag, got '{token}'");
                }

                var flag = token[2..];
                if (Array.IndexOf(allowedFlags, flag) < 0)
                {
                    return (null, $"unknown flag '--{flag}' for command '{command}'");
                }

                if (!values.TryAdd(flag, args[index + 1]))
                {
                    return (null, $"duplicate flag '--{flag}'");
                }
            }

            var data = values.GetValueOrDefault("data");
            var node = values.GetValueOrDefault("node");
            if (string.IsNullOrWhiteSpace(data) || string.IsNullOrWhiteSpace(node))
            {
                return (null, "required flags --data and --node must be non-empty");
            }

            var run = values.GetValueOrDefault("run") ?? string.Empty;
            if (requiresRun && string.IsNullOrWhiteSpace(run))
            {
                return (null, $"required flag --run must be non-empty for command '{command}'");
            }

            if (!TryParseNumber(values, "batch", PlatformMigrationOptions.DefaultBatchSize, 1, out var batch, out var error)
                || !TryParseNumber(values, "quiet-seconds", 5, 0, out var quietSeconds, out error)
                || !TryParseNumber(values, "users", 40, 1, out var users, out error))
            {
                return (null, error);
            }

            return (
                new Arguments(
                    command,
                    data,
                    run,
                    node,
                    batch,
                    values.ContainsKey("quiet-seconds")
                        ? TimeSpan.FromSeconds(quietSeconds)
                        : PlatformMigrationOptions.DefaultQuietWindow,
                    users),
                null);
        }

        private static bool TryParseNumber(
            Dictionary<string, string> values,
            string name,
            int fallback,
            int minimum,
            out int result,
            out string? error)
        {
            if (!values.TryGetValue(name, out var raw))
            {
                result = fallback;
                error = null;
                return true;
            }

            if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) || parsed < minimum)
            {
                result = fallback;
                error = $"invalid --{name} value '{raw}': expected integer >= {minimum}";
                return false;
            }

            result = parsed;
            error = null;
            return true;
        }
    }
}
