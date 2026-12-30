using System.Text.Json;
using TerraScale;
using AppBundles = TerraScale.Hosting.AppBundles;
using HostingJson = TerraScale.Hosting.HostingJson;
using HostingLimits = TerraScale.Hosting.HostingLimits;

namespace TerraScale.Cli;

internal static class RemoteApps
{
    internal static async Task<int> InvokeAsync(
        Uri endpoint,
        string projectId,
        string appName,
        string token,
        string path,
        string body,
        string? expectedVersion,
        bool json,
        CancellationToken ct)
    {
        using var client = new TerraScaleClient(endpoint, token);
        var request = new InvokeAppRequest(path, body, expectedVersion);
        return await client.Apps.InvokeAsync(projectId, appName, request, ct) switch
        {
            InvokeAppResponse response => WriteResponse(response, json),
            ApiFailure failure => Error(failure, "invoke", json),
        };
    }

    private static int WriteResponse(InvokeAppResponse response, bool json)
    {
        var failed = response.Status >= 400;
        var output = failed ? Console.Error : Console.Out;
        if (json)
        {
            output.WriteLine(JsonSerializer.Serialize(response, HostingJson.Options));
        }
        else
        {
            output.Write(response.Body);
            if (!Console.IsOutputRedirected && response.Body.Length > 0 && !response.Body.EndsWith('\n'))
            {
                output.WriteLine();
            }
        }

        return failed ? 1 : 0;
    }

    internal static async Task<int> RunAsync(
        string command,
        Uri endpoint,
        string projectId,
        string appName,
        string token,
        byte[]? component,
        string? version,
        string? expectedVersion,
        string? database,
        bool readOnly,
        bool createOnly,
        bool json,
        CancellationToken ct)
    {
        using var client = new TerraScaleClient(endpoint, token);
        var apps = client.Apps;
        try
        {
            if (command == "list")
            {
                return await apps.ListAsync(projectId, ct) switch
                {
                    HostedReleaseAppList list => List(list, json),
                    ApiFailure failure => Error(failure, command, json),
                };
            }

            if (command == "status")
            {
                return await apps.GetAsync(projectId, appName, ct) switch
                {
                    HostedReleaseAppInfo app => ShowReleaseApp(app, "App", json, history: true),
                    ApiFailure failure => Error(failure, command, json),
                };
            }

            if (command == "deploy")
            {
                if (component is not { Length: > 0 and <= HostingLimits.MaxComponentBytes })
                {
                    return Error($"Deploy requires a WebAssembly component of 1 to {HostingLimits.MaxComponentBytes} bytes.", json);
                }

                var request = new DeployAppRequest(component, expectedVersion, database, readOnly, createOnly).Compressed();
                if (request.Component.Length > DeployAppRequest.MaxPackageBytes)
                {
                    return Error($"Compressed app is {request.Component.Length} bytes. Reduce it to 1 MiB or less.", json);
                }
                var digest = AppBundles.Digest(component);
                return await apps.DeployAsync(projectId, appName, request, ct) switch
                {
                    HostedAppInfo app when app.Version != digest =>
                        Error($"The server activated {app.Version}, not the uploaded build {digest}. Run ts status before retrying.", json),
                    HostedAppInfo app => Show(app, "Deployed", json),
                    ApiFailure failure => Error(failure, command, json),
                };
            }

            if (command == "rollback")
            {
                var request = new RollbackAppRequest(version, expectedVersion);
                return await apps.RollbackAsync(projectId, appName, request, ct) switch
                {
                    HostedReleaseAppInfo app => ShowReleaseApp(app, "Rolled back", json),
                    ApiFailure failure => Error(failure, command, json),
                };
            }

            if (command == "delete")
            {
                return await apps.DeleteAsync(projectId, appName, ct) switch
                {
                    DeletedAppResponse deleted => Write(json ? JsonSerializer.Serialize(deleted, HostingJson.Options) : $"Deleted {deleted.Id}"),
                    ApiFailure failure => Error(failure, command, json),
                };
            }

            return Error("Use list, status, deploy, rollback or delete.", json);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Error("Canceled. Check app status before retrying.", json, 130);
        }
    }

    private static int List(HostedReleaseAppList list, bool json)
    {
        if (json)
        {
            return Write(JsonSerializer.Serialize(list, HostingJson.Options));
        }

        if (list.Items.Count == 0)
        {
            return Write("No apps deployed.");
        }

        Console.WriteLine("NAME\tURL\tACTIVE VERSION");
        foreach (var app in list.Items)
        {
            Console.WriteLine($"{app.Name}\t{app.Url}\t{app.Version}");
        }

        return 0;
    }

    private static int ShowReleaseApp(HostedReleaseAppInfo app, string label, bool json, bool history = false)
    {
        if (json)
        {
            return Write(JsonSerializer.Serialize(app, HostingJson.Options));
        }

        Console.WriteLine($"{label} {app.Name}");
        Console.WriteLine($"URL  {app.Url}");
        Console.WriteLine($"Active version  {app.Version}");
        if (history)
        {
            Console.WriteLine("Release history");
            foreach (var release in app.Releases)
            {
                var active = release.Version == app.Version ? " (active)" : "";
                Console.WriteLine($"  {release.Version}  {release.CreatedAt:u}  {release.ModuleBytes} bytes{active}");
            }
        }

        return 0;
    }

    private static int Show(HostedAppInfo app, string label, bool json, bool history = false)
    {
        if (json)
        {
            return Write(JsonSerializer.Serialize(app, HostingJson.Options));
        }

        Console.WriteLine($"{label} {app.Name}");
        Console.WriteLine($"URL  {app.Url}");
        Console.WriteLine($"Active version  {app.Version}");
        var activeRelease = app.Releases.FirstOrDefault(r => r.Version == app.Version)
            ?? (app.Releases.Count > 0 ? app.Releases[0] : null);
        if (activeRelease?.Database is { } database)
        {
            Console.WriteLine($"Database  {database.Name} ({(database.ReadOnly ? "read-only" : "read/write")})");
        }
        if (history)
        {
            Console.WriteLine("Release history");
            foreach (var release in app.Releases)
            {
                var active = release.Version == app.Version ? " (active)" : "";
                var dbSuffix = release.Database is { } db ? $"  db:{db.Name}{(db.ReadOnly ? " (read-only)" : "")}" : "";
                Console.WriteLine($"  {release.Version}  {release.CreatedAt:u}  {release.Bytes} bytes{dbSuffix}{active}");
            }
        }

        return 0;
    }

    private static int Write(string message)
    {
        Console.WriteLine(message);
        return 0;
    }

    private static int Error(ApiFailure failure, string command, bool json)
    {
        var message = failure switch
        {
            ValidationFailed v when command == "deploy" => Detail("Deploy rejected. Check the component, app name and expected version.", v.Message),
            ValidationFailed v when command == "rollback" => Detail("Rollback rejected. Run ts status to check available versions.", v.Message),
            ValidationFailed v when command == "invoke" => Detail("Invocation rejected. Check the function path, body and expected version.", v.Message),
            ValidationFailed v => Detail("Invalid request. Check the project ID and app name.", v.Message),
            Unauthorized u => Detail("Authentication failed. Check your token.", u.Message),
            Forbidden { Code: "feature_disabled" } f => Detail("App hosting is disabled for this account or project.", f.Message),
            Forbidden f => Detail("Access denied. Check your project permissions and token scope.", f.Message),
            PlanLimitExceeded p => Detail("Plan limit reached. Check your project limits.", p.Message),
            NotFound n when command == "rollback" => Detail("App or release not found. Run ts status to check available versions.", n.Message),
            NotFound n => Detail("Project or app not found. Check the project ID and app name.", n.Message),
            Conflict { Code: "no_previous_release" } => "This app has no previous release to roll back to.",
            Conflict { Code: "app_already_exists" } => "That app already exists. Choose a new name or update its active release.",
            Conflict { Code: "app_limit" } => "This project has reached its app limit.",
            Conflict { Code: "database_binding_changed" } => "Restore the release’s original database permissions or build a new version.",
            Conflict c => Detail("The app changed. Run ts status and check the active version before retrying.", c.Message),
            PayloadTooLarge when command == "invoke" => "The function request is too large.",
            PayloadTooLarge => $"Reduce the component size to 1 MiB compressed ({HostingLimits.MaxComponentBytes} bytes uncompressed) or less.",
            RateLimited r => r.RetryAfterSeconds is { } seconds
                ? $"Rate limit reached. Wait {seconds}s before retrying."
                : "Rate limit reached. Wait before retrying.",
            ServiceUnavailable { Code: "hosting_disabled" } => "App hosting is disabled. Check the endpoint or contact the server admin.",
            ServiceUnavailable s => Detail("App hosting is unavailable. Try again later.", s.Message),
            ServerFailure s => Detail("Server error. Try again later.", s.Message),
            UnexpectedResponse => "Unexpected response. Check the TerraScale API endpoint.",
            TransportFailure t => Detail("Connection failed. Check the endpoint and network.", t.Message),
            RequestTimedOut => "Request timed out. Check the connection.",
        };

        if (failure.OutcomeUnknown && failure.Code != "hosting_disabled")
        {
            message = command == "invoke"
                ? "The function may have run. Check its effects before retrying."
                : "The change may have succeeded. Run ts status before retrying.";
        }

        return Program.Error(message, json, failure.Code, failure.RequestId);
    }

    private static string Detail(string fallback, string? serverMessage) =>
        !string.IsNullOrWhiteSpace(serverMessage) ? serverMessage : fallback;

    private static int Error(string message, bool json, int exitCode = 1) =>
        Program.Error(message, json, exitCode == 130 ? "canceled" : "error", exitCode: exitCode);
}
