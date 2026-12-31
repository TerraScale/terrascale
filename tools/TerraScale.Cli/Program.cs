using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using TerraScale.Cli.Apps;
using TerraScale.Cli.Auth;
using TerraScale.Cli.Updates;

namespace TerraScale.Cli;

internal static class Program
{
    internal static readonly JsonSerializerOptions CompactJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        MaxDepth = 64,
    };

    private const string Help = """
        ts deploy [folder]    Publish an app or a static website
        ts doctor [folder]    Check setup and suggest fixes
        ts dev [folder]       Run locally and watch for changes
        ts new <name>         Create an app
        ts preview [folder]   Publish a preview
        ts login              Sign in
        ts logs [app]         Read app logs
        ts help all           Show all commands
        """;

    internal static bool Interactive(bool json) =>
        !json && !Console.IsInputRedirected && !Console.IsOutputRedirected && !Console.IsErrorRedirected
        && (ReadEnv("CI") is null or "0" || string.Equals(ReadEnv("CI"), "false", StringComparison.OrdinalIgnoreCase));

    public static async Task<int> Main(string[] args)
    {
        using var shutdown = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            shutdown.Cancel();
        };
        try
        {
            if (args is ["doctor", ..] or ["help", "doctor", ..])
            {
                return await RunAsync(args, shutdown.Token);
            }
            return await SelfUpdater.RunAtStartupAsync(args, shutdown.Token) ?? await RunAsync(args, shutdown.Token);
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
        {
            return 130;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or JsonException)
        {
            return Error(error.Message, args.Contains("--json", StringComparer.Ordinal), "invalid_request");
        }
    }

    private static async Task<int> RunAsync(string[] args, CancellationToken ct)
    {
        var json = args.Contains("--json", StringComparer.Ordinal);
        var words = args.Where(static arg => arg != "--json").ToArray();
        if (words is [] or ["help"] or ["--help"] or ["-h"])
        {
            return Print(Help, json);
        }
        if (words is ["--version"] or ["-v"] or ["-V"] or ["version"])
        {
            Console.WriteLine(json ? JsonSerializer.Serialize(new { version = CliInfo.Version }, CompactJson) : CliInfo.Version);
            return 0;
        }
        if (words is ["help", "all"])
        {
            return Print(AppCommand.HelpText + """


                ts doctor [folder] [--fix] [--json]    Check setup and fix safe issues
                ts login                Sign in
                ts logout               Sign out
                ts functions COMMAND    Manage JavaScript functions
                ts schema COMMAND       Manage schemas and generate types
                ts branch COMMAND       Create and compare branches
                ts domain COMMAND       Manage domains
                ts transfer COMMAND     Transfer a project
                ts migrate SOURCE PATH  Import data
                ts info [folder]        Show runtime and app details
                ts --version            Show the CLI version
                """, json);
        }
        if (words is ["help", var topic])
        {
            args = json ? [topic, "--help", "--json"] : [topic, "--help"];
        }
        else if (words[0] == "help")
        {
            return Error("Run ts help all to see available commands.", json, "invalid_arguments");
        }
        if (args is ["transfer", "start" or "accept", ..] && !Interactive(json)
            && !args.Contains("--password-stdin", StringComparer.Ordinal) && !args.Any(static a => a is "--help" or "-h"))
        {
            return Error("Pipe your password with --password-stdin.", json, "invalid_arguments");
        }
        return args[0] switch
        {
            "doctor" => await Doctor.DoctorCommand.RunAsync(args[1..], ct),
            "login" => await LoginCommand.RunAsync(args[1..], ct),
            "logout" => await LogoutCommand.RunAsync(args[1..], ct),
            "domain" => await ManagementCommand.RunAsync(args, ct),
            "transfer" => await TransferCommand.RunAsync(args, ct),
            "migrate" => await MigrateCommand.RunAsync(args, ct),
            "schema" => await SchemaCommand.RunAsync(args, ct),
            "branch" => await BranchCommand.RunAsync(args, ct),
            "functions" => await FunctionsCommand.RunAsync(args, ct),
            "info" => await InfoCommand.RunAsync(args, ct),
            "sdk" => Error("Use your language's package manager to update the app SDK.", json, "invalid_arguments", exitCode: AppExitCodes.Usage),
            "invoke" => Error("Call the deployed HTTP route directly. Run ts routes to list routes.", json, "invalid_arguments", exitCode: AppExitCodes.Usage),
            "app" => await AppCommand.RunAsync(args, ct),
            _ => await AppCommand.RunAsync(["app", .. args], ct),
        };
    }

    internal static int Print(string help, bool json)
    {
        Console.WriteLine(json ? JsonSerializer.Serialize(new { help }, CompactJson) : help);
        return 0;
    }

    internal static void SplitOption(string token, out string flag, out string? value)
    {
        if (token.StartsWith("--", StringComparison.Ordinal))
        {
            var eq = token.IndexOf('=');
            if (eq > 2)
            {
                flag = token[..eq];
                value = token[(eq + 1)..];
                return;
            }
        }

        flag = token;
        value = null;
    }

    internal static string? ReadEnv(params ReadOnlySpan<string> names)
    {
        foreach (var name in names)
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return null;
    }

    internal static bool HasControlChars(string value)
    {
        foreach (var ch in value)
        {
            if (char.IsControl(ch))
            {
                return true;
            }
        }

        return false;
    }

    internal static async ValueTask<(CliConnection? Connection, int Exit)> RemoteAsync(
        bool json, CancellationToken ct, bool owner = false, bool optionalProject = false) =>
        await CliConnections.ResolveAsync(null, Interactive(json), ct, owner, optionalProject) switch
        {
            CliConnection connection => (connection, 0),
            CliAuthFailure failure => (null, Error(failure.Message, json, failure.Code)),
        };

    internal static int Error(string message, bool json = false, string code = "error", string? requestId = null, int exitCode = 1)
    {
        if (json)
        {
            Console.Out.WriteLine(SerializeErrorJson(message, code, requestId));
        }
        else
        {
            var suffix = !string.IsNullOrWhiteSpace(requestId) ? $" (request {requestId})" : "";
            Console.Error.WriteLine($"{message}{suffix}");
        }

        return exitCode;
    }

    internal static string SerializeErrorJson(string message, string code = "error", string? requestId = null)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("error", message);
            writer.WriteString("code", string.IsNullOrWhiteSpace(code) ? "error" : code);
            if (!string.IsNullOrWhiteSpace(requestId))
            {
                writer.WriteString("requestId", requestId);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
