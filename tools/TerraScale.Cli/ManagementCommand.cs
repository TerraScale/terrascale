using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using TerraScale.Hosting;
using TerraScale;

namespace TerraScale.Cli;

internal static class ManagementCommand
{
    internal static int Help(string command)
    {
        Console.WriteLine(command == "domain" ? """
            ts domain list
            ts domain add HOST --app APP [--path /team]
            ts domain verify ID
            ts domain remove ID --yes

            Publish the returned DNS challenge before verification. Quote wildcard hosts.
            Confirm HTTPS and edge routing before sending traffic.
            """ : """
            ts container list
            ts container status SERVICE
            ts container usage
            ts container rollback SERVICE --expected-version NUMBER [--to NUMBER]
            ts container deploy SERVICE --image REPOSITORY@sha256:DIGEST --expected-version VERSION

            Use the current version shown by list. A release request is separate from
            application deployment. Check the active image after the rollout.
            """);
        Console.WriteLine("Set TS_API_URL, TS_PROJECT_ID and TS_OWNER_TOKEN. Add --json for compact output.");
        return 0;
    }

    internal static async Task<int> RunAsync(string[] args, CancellationToken ct)
    {
        var command = args[0];
        if (args is [_] or [_, "help" or "--help" or "-h"])
        {
            return Help(command);
        }

        var action = args[1];
        var json = args.Skip(2).Any(static arg => arg == "--json");
        var positionals = new List<string>(2);
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 2; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg is "--help" or "-h")
            {
                return Help(command);
            }

            if (string.IsNullOrWhiteSpace(arg))
            {
                return Invalid();
            }

            if (!arg.StartsWith('-'))
            {
                positionals.Add(arg);
                continue;
            }

            Program.SplitOption(arg, out var flag, out var inlineValue);
            var toggle = flag == "--json" || (command == "domain" && action == "remove" && flag == "--yes");
            var valued = (command == "domain" && action == "add" && flag is "--app" or "--path")
                || (command == "container" && action == "rollback" && flag is "--expected-version" or "--to")
                || (command == "container" && action == "deploy" && flag is "--image" or "--expected-version");
            if (toggle)
            {
                if (inlineValue is not null || !options.TryAdd(flag, ""))
                {
                    return Invalid();
                }
                continue;
            }

            if (!valued)
            {
                return Invalid();
            }

            string value;
            if (inlineValue is not null)
            {
                if (string.IsNullOrWhiteSpace(inlineValue))
                {
                    return Invalid();
                }
                value = inlineValue;
            }
            else
            {
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith('-'))
                {
                    return Invalid();
                }
                value = args[++i];
            }

            if (!options.TryAdd(flag, value))
            {
                return Invalid();
            }
        }

        if (command == "domain" && action == "remove" && positionals.Count == 1 && ValidId(positionals[0]) && !options.ContainsKey("--yes"))
        {
            return Error("confirmation_required", "Removing a domain disconnects its routing. Run ts domain remove ID --yes.", json);
        }

        if (command == "container" && action is "status" or "rollback" or "deploy" && positionals.Count == 1
            && string.Equals(positionals[0], "usage", StringComparison.OrdinalIgnoreCase))
        {
            return Error("invalid_service", "'usage' is reserved. Run ts container usage to view container usage.", json);
        }

        Func<AppsClient, string, Task<int>>? send = (command, action) switch
        {
            ("domain", "list") when positionals.Count == 0 && OnlyJson(options) =>
                async (apps, project) => await apps.ListDomainsAsync(project, ct) switch
                {
                    AppDomainList result => WriteObject(result, json),
                    ApiFailure failure => Fail(failure),
                },
            ("domain", "add") when positionals.Count == 1
                && options.TryGetValue("--app", out var app) && AppOrigins.IsValidName(app)
                && (!options.TryGetValue("--path", out var path) || path.StartsWith('/')) =>
                async (apps, project) => await apps.AddDomainAsync(project, positionals[0], options.GetValueOrDefault("--path", "/"), app, tenantId: null, ct) switch
                {
                    AppDomainInfo result => WriteObject(result, json),
                    ApiFailure failure => Fail(failure),
                },
            ("domain", "verify") when positionals.Count == 1 && ValidId(positionals[0]) && OnlyJson(options) =>
                async (apps, project) => await apps.VerifyDomainAsync(project, positionals[0], ct) switch
                {
                    AppDomainInfo result => WriteObject(result, json),
                    ApiFailure failure => Fail(failure),
                },
            ("domain", "remove") when positionals.Count == 1 && ValidId(positionals[0]) && options.ContainsKey("--yes") =>
                async (apps, project) => await apps.DeleteDomainAsync(project, positionals[0], ct) switch
                {
                    DeletedAppDomainResponse result => WriteObject(result, json),
                    ApiFailure failure => Fail(failure),
                },
            ("container", "list") when positionals.Count == 0 && OnlyJson(options) =>
                async (apps, project) => WriteManagement(await apps.ListContainersAsync(project, ct)),
            ("container", "status") when positionals.Count == 1 && RegistryCommand.ValidService(positionals[0]) && OnlyJson(options) =>
                async (apps, project) => WriteManagement(await apps.GetContainerAsync(project, positionals[0], ct)),
            ("container", "usage") when positionals.Count == 0 && OnlyJson(options) =>
                async (apps, project) => WriteManagement(await apps.GetContainerUsageAsync(project, ct)),
            ("container", "rollback") when positionals.Count == 1 && RegistryCommand.ValidService(positionals[0])
                && options.TryGetValue("--expected-version", out var expected) && Version(expected, out var current)
                && TryTargetVersion(options, current, out var target) =>
                async (apps, project) => WriteManagement(await apps.RollbackContainerAsync(project, positionals[0], current, target, ct)),
            ("container", "deploy") when positionals.Count == 1 && RegistryCommand.ValidService(positionals[0])
                && options.TryGetValue("--image", out var image) && Pinned(image)
                && options.TryGetValue("--expected-version", out var expected) && Version(expected, out var current) =>
                async (apps, project) => WriteManagement(await apps.DeployContainerAsync(project, positionals[0], image, current, ct)),
            _ => null,
        };
        if (send is null)
        {
            return Invalid();
        }

        if (!Program.TryReadRemote(out var endpoint, out var project, out var token, owner: true))
        {
            return Error("configuration", "Set TS_API_URL (HTTPS or loopback HTTP), TS_PROJECT_ID and TS_OWNER_TOKEN.", json);
        }

        using var client = new TerraScaleClient(new TerraScaleClientOptions { BaseUrl = endpoint, Token = token, MaxAttempts = 1 });
        try
        {
            return await send(client.Apps, project);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Error("canceled", "Canceled.", json, 130);
        }

        int WriteManagement(AppManagementOutcome outcome) => outcome switch
        {
            JsonElement result => Write(result, json),
            ApiFailure failure => Fail(failure),
        };

        int Fail(ApiFailure failure) => Error(failure.Code, failure.OutcomeUnknown
            ? $"The request outcome is unknown. Run ts {command} list before retrying."
            : failure.Message, json, requestId: failure.RequestId);

        int Invalid() => Error("invalid_arguments", $"Check the arguments. Run ts {command} help.", json);
    }

    private static bool OnlyJson(Dictionary<string, string> options) =>
        options.Count == 0 || (options.Count == 1 && options.ContainsKey("--json"));

    private static bool TryTargetVersion(Dictionary<string, string> options, long current, out long? target)
    {
        if (!options.TryGetValue("--to", out var raw))
        {
            target = null;
            return true;
        }
        if (Version(raw, out var value) && value > 0 && value < current)
        {
            target = value;
            return true;
        }
        target = null;
        return false;
    }

    private static bool Version(string text, out long value) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);

    private static bool ValidId(string id) =>
        id.Length > 0 && char.IsAsciiLetterOrDigit(id[0]) && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static readonly SearchValues<char> DigestDigits = SearchValues.Create("0123456789abcdef");

    private static bool Pinned(string image)
    {
        var index = image.IndexOf("@sha256:", StringComparison.Ordinal);
        return index > 0 && index + 72 == image.Length && image.AsSpan(index + 8).IndexOfAnyExcept(DigestDigits) < 0;
    }

    private static int Write(JsonElement result, bool json)
    {
        var buffer = new ArrayBufferWriter<byte>(512);
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = !json }))
        {
            result.WriteTo(writer);
        }
        Console.Out.WriteLine(Encoding.UTF8.GetString(buffer.WrittenSpan));
        return 0;
    }

    private static readonly JsonSerializerOptions IndentedJson = new(Program.CompactJson) { WriteIndented = true };

    private static int WriteObject<T>(T value, bool json)
    {
        Console.Out.WriteLine(JsonSerializer.Serialize(value, json ? Program.CompactJson : IndentedJson));
        return 0;
    }

    private static int Error(string code, string message, bool json, int exitCode = 1, string? requestId = null) =>
        Program.Error(message, json, code, requestId, exitCode);
}
