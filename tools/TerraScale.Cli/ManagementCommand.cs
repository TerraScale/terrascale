using System.Buffers;
using System.Globalization;
using System.Text.Json;
using TerraScale.Hosting;
using TerraScale.Sdk;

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

        var json = args.Contains("--json", StringComparer.Ordinal);
        var parts = args.Where(arg => arg != "--json").ToArray();
        if (parts.Length + (json ? 1 : 0) != args.Length || parts.Any(string.IsNullOrWhiteSpace))
        {
            return Invalid();
        }

        Func<AppsClient, string, Task<AppManagementOutcome>>? send = parts switch
        {
            ["domain", "list"] => (apps, project) => apps.ListDomainsAsync(project, ct),
            ["domain", "add", var host, "--app", var app] when AppOrigins.IsValidName(app) =>
                (apps, project) => apps.AddDomainAsync(project, host, "/", app, ct),
            ["domain", "add", var host, "--app", var app, "--path", var path] when AppOrigins.IsValidName(app) && path.StartsWith('/') =>
                (apps, project) => apps.AddDomainAsync(project, host, path, app, ct),
            ["domain", "verify", var id] when ValidId(id) => (apps, project) => apps.VerifyDomainAsync(project, id, ct),
            ["domain", "remove", var id, "--yes"] when ValidId(id) => (apps, project) => apps.DeleteDomainAsync(project, id, ct),
            ["container", "list"] => (apps, project) => apps.ListContainersAsync(project, ct),
            ["container", "status", var service] when ValidId(service) => (apps, project) => apps.GetContainerAsync(project, service, ct),
            ["container", "rollback", var service, "--expected-version", var expected]
                when ValidId(service) && Version(expected, out var current) =>
                    (apps, project) => apps.RollbackContainerAsync(project, service, current, null, ct),
            ["container", "rollback", var service, "--expected-version", var expected, "--to", var to]
                when ValidId(service) && Version(expected, out var current) && Version(to, out var target) && target > 0 && target < current =>
                    (apps, project) => apps.RollbackContainerAsync(project, service, current, target, ct),
            ["container", "usage"] => (apps, project) => apps.GetContainerUsageAsync(project, ct),
            ["container", "deploy", var service, "--image", var image, "--expected-version", var expected]
                when ValidId(service) && Pinned(image) && Version(expected, out var current) =>
                    (apps, project) => apps.DeployContainerAsync(project, service, image, current, ct),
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
        return await send(client.Apps, project) switch
        {
            JsonElement result => Write(result, json),
            ApiFailure failure => Error(failure.Code, failure.OutcomeUnknown
                ? $"The request outcome is unknown. Run ts {command} list before retrying."
                : failure.Message, json),
        };

        int Invalid() => Error("invalid_arguments", $"Check the arguments. Run ts {command} help.", json);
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
        using (var writer = new Utf8JsonWriter(Console.OpenStandardOutput(), new JsonWriterOptions { Indented = !json }))
        {
            result.WriteTo(writer);
        }
        Console.WriteLine();
        return 0;
    }

    private static int Error(string code, string message, bool json) =>
        Program.Error(json ? JsonSerializer.Serialize(new { code, message }, HostingJson.Options) : message);
}
