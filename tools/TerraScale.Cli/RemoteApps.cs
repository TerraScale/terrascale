using System.Text.Json;
using TerraScale.Sdk;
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
        IReadOnlyList<string>? queues,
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
                    HostedAppList list => List(list, json),
                    ApiFailure failure => Error(failure, command, json),
                };
            }

            if (command == "status")
            {
                return await apps.GetAsync(projectId, appName, ct) switch
                {
                    HostedAppInfo app => Show(app, "App", json, history: true),
                    ApiFailure failure => Error(failure, command, json),
                };
            }

            if (command == "deploy")
            {
                if (component is not { Length: > 0 and <= HostingLimits.MaxComponentBytes })
                {
                    return Error($"Deploy requires a WebAssembly component of 1 to {HostingLimits.MaxComponentBytes} bytes.", json);
                }

                var request = new DeployAppRequest(component, expectedVersion, database, readOnly, createOnly, queues).Compressed();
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
                    HostedAppInfo app => Show(app, "Rolled back", json),
                    ApiFailure failure => Error(failure, command, json),
                };
            }

            if (command == "delete")
            {
                return await apps.DeleteAsync(projectId, appName, ct) switch
                {
                    DeletedResponse deleted => Write(json ? JsonSerializer.Serialize(deleted, HostingJson.Options) : $"Deleted {deleted.Id}"),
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

    private static int List(HostedAppList list, bool json)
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

    private static int Show(HostedAppInfo app, string label, bool json, bool history = false)
    {
        if (json)
        {
            return Write(JsonSerializer.Serialize(app, HostingJson.Options));
        }

        Console.WriteLine($"{label} {app.Name}");
        Console.WriteLine($"URL  {app.Url}");
        Console.WriteLine($"Active version  {app.Version}");
        if (app.Releases[0].Database is { } database)
        {
            Console.WriteLine($"Database  {database.Name} ({(database.ReadOnly ? "read-only" : "read/write")})");
        }
        if (app.Releases[0].Queues is { Count: > 0 } queues)
        {
            Console.WriteLine($"Queue workers  {string.Join(", ", queues)}");
        }
        if (history)
        {
            Console.WriteLine("Release history");
            foreach (var release in app.Releases)
            {
                var active = release.Version == app.Version ? " (active)" : "";
                Console.WriteLine($"  {release.Version}  {release.CreatedAt:u}  {release.Bytes} bytes{active}");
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
            ValidationFailed when command == "deploy" => "Deploy rejected. Check the component, app name and expected version.",
            ValidationFailed when command == "rollback" => "Rollback rejected. Run ts status to check available versions.",
            ValidationFailed when command == "invoke" => "Invocation rejected. Check the function path, body and expected version.",
            ValidationFailed => "Invalid request. Check the project ID and app name.",
            Unauthorized => "Authentication failed. Check your token.",
            Forbidden => "Access denied. Check your project permissions and token scope.",
            PlanLimitExceeded => "Plan limit reached. Check your project limits.",
            NotFound when command == "rollback" => "App or release not found. Run ts status to check available versions.",
            NotFound => "Project or app not found. Check the project ID and app name.",
            Conflict { Code: "app_already_exists" } => "That app already exists. Choose a new name or update its active release.",
            Conflict { Code: "app_limit" } => "This project has reached its app limit.",
            Conflict { Code: "database_binding_changed" } => "Restore the release’s original database permissions or build a new version.",
            Conflict { Code: "queue_binding_changed" } => "Specify the release’s original queues or build a new version.",
            Conflict { Code: "no_previous_release" } => "This app has no previous release to roll back to.",
            Conflict => "The app changed. Run ts status and check the active version before retrying.",
            PayloadTooLarge when command == "invoke" => "The function request is too large.",
            PayloadTooLarge => $"Reduce the component size to {HostingLimits.MaxComponentBytes} bytes or less.",
            RateLimited => "Rate limit reached. Wait before retrying.",
            ServiceUnavailable { Code: "hosting_disabled" } => "App hosting is disabled. Check the endpoint or contact the server admin.",
            ServiceUnavailable => "App hosting is unavailable. Try again later.",
            ServerFailure => "Server error. Try again later.",
            UnexpectedResponse => "Unexpected response. Check the TerraScale API endpoint.",
            TransportFailure => "Connection failed. Check the endpoint and network.",
            RequestTimedOut => "Request timed out. Check the connection.",
        };

        if (failure.OutcomeUnknown && failure.Code != "hosting_disabled")
        {
            message = command == "invoke"
                ? "The function may have run. Check its effects before retrying."
                : "The change may have succeeded. Run ts status before retrying.";
        }

        return Error(message, json);
    }

    private static int Error(string message, bool json, int exitCode = 1)
    {
        Console.Error.WriteLine(json ? JsonSerializer.Serialize(new { error = message }, HostingJson.Options) : message);
        return exitCode;
    }
}
