using System.Net.Http.Headers;
using System.Text.Json;

namespace TerraScale.Cli.Auth;

internal sealed record CliConnection(Uri Endpoint, string ProjectId, string Token)
{
    public string? ProjectName { get; init; }
    public bool IsGitHub { get; init; }
    public override string ToString() => $"{Endpoint} {ProjectId}";
}

internal sealed record CliAuthFailure(string Message, string Code);
internal readonly union CliConnectionResult(CliConnection, CliAuthFailure);

internal static class LoginCommand
{
    public static async ValueTask<int> RunAsync(string[] args, CancellationToken ct)
    {
        var json = args.Contains("--json", StringComparer.Ordinal);
        string? endpoint = null;
        string? project = null;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--json": break;
                case "--endpoint" when i + 1 < args.Length: endpoint = args[++i]; break;
                case "--project" when i + 1 < args.Length: project = args[++i]; break;
                case "--help" or "-h" or "help":
                    return Program.Print("ts login [--endpoint URL] [--project ID] [--json]  Sign in and link this folder.", json);
                default: return Program.Error("Run ts login --help.", json, "invalid_arguments");
            }
        }
        var result = await CliConnections.ConnectAsync(null, Program.Interactive(json), true, endpoint, ct, json, project);
        return result switch
        {
            CliConnection connection => Success(connection, json),
            CliAuthFailure { Code: "selection_required" } => 0,
            CliAuthFailure failure => Program.Error(failure.Message, json, failure.Code),
        };
    }

    private static int Success(CliConnection connection, bool json)
    {
        if (json)
        {
            CliConnections.WriteJson(new { signedIn = true, connection.ProjectId, connection.Endpoint });
        }
        return 0;
    }
}

internal static class LogoutCommand
{
    public static async ValueTask<int> RunAsync(string[] args, CancellationToken ct)
    {
        var json = args.Contains("--json", StringComparer.Ordinal);
        args = args.Where(arg => arg != "--json").ToArray();
        if (args is ["--help" or "-h" or "help"])
        {
            return Program.Print("ts logout [--endpoint URL] [--json]  End the saved session.", json);
        }
        if (args is not ([] or ["--endpoint", _]))
        {
            return Program.Error("Run ts logout --help.", json, "invalid_arguments");
        }
        return await CliConnections.LogoutAsync(args.ElementAtOrDefault(1), json, ct);
    }
}

internal static partial class CliConnections
{
    private const string DefaultEndpoint = "https://api.terrascale.tech";
    private const string Variables = "TS_API_URL, TS_PROJECT_ID and TS_API_KEY";
    private static readonly CliAuthFailure Missing = new($"Run ts login in this folder. In CI, set {Variables}.", "sign_in_required");
    private static readonly CliAuthFailure MissingOwner = new("Run ts login in this folder. In CI, set TS_API_URL, TS_PROJECT_ID and TS_OWNER_TOKEN.", "sign_in_required");
    private static readonly CliAuthFailure InvalidEndpoint = new("Use an HTTPS endpoint or loopback HTTP.", "invalid_endpoint");
    private static readonly CliAuthFailure Unavailable = new("Could not reach TerraScale. Check your connection and try again.", "network_error");
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(12),
    };
    private static readonly TimeProvider Clock = TimeProvider.System;
    private sealed record Link(string ProjectId, string Name, string Endpoint);
    private sealed record Project(string Id, string Name);
    private sealed record Projects(Project[] Items, string? NextCursor);
    private sealed record Session(string Endpoint, string AccessToken, DateTimeOffset ExpiresAt)
    {
        public override string ToString() => Endpoint;
    }
    private readonly union SessionResult(Session, CliAuthFailure);

    private static Uri? Endpoint(string? value) =>
        value != null && !Program.HasControlChars(value) && Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.UserInfo == "" && uri.Query == "" && uri.Fragment == ""
        && (uri.Scheme == "https" || uri.Scheme == "http" && uri.IsLoopback)
            ? new Uri(uri.AbsoluteUri.TrimEnd('/') + "/") : null;

    private static string LinkPath(string? directory) =>
        Path.Combine(directory ?? Environment.CurrentDirectory, ".terrascale", "project.json");

    private static async Task<Link?> ReadLinkAsync(string path, CancellationToken ct) =>
        File.Exists(path) ? JsonSerializer.Deserialize<Link>(await File.ReadAllTextAsync(path, ct), Program.CompactJson) : null;

    internal static CliConnectionResult? EnvironmentConnection(bool owner = false, bool optionalProject = false)
    {
        var api = Program.ReadEnv("TS_API_URL", "TS_URL", "TERRASCALE_URL");
        var id = Program.ReadEnv("TS_PROJECT_ID", "TERRASCALE_PROJECT_ID");
        var token = owner ? Program.ReadEnv("TS_OWNER_TOKEN", "TERRASCALE_TOKEN")
            : Program.ReadEnv("TS_API_KEY", "TS_KEY", "TERRASCALE_API_KEY");
        if (api == null || token == null || id == null && !optionalProject)
        {
            return null;
        }
        if (Endpoint(api) is not { } endpoint)
        {
            return InvalidEndpoint;
        }
        if (Program.HasControlChars(token) || id != null && Program.HasControlChars(id))
        {
            return new CliAuthFailure("Run ts login. In CI, check the project ID and credentials.", "configuration");
        }
        return new CliConnection(endpoint, id ?? "", token);
    }

    internal static async ValueTask<CliConnection?> DevelopmentAsync(string directory, CancellationToken ct)
    {
        if (EnvironmentConnection() is { } configured)
        {
            return configured switch
            {
                CliConnection connection => connection,
                CliAuthFailure => null,
            };
        }
        var session = await InspectAsync(directory, ct);
        return session is { Server.IsLoopback: true, Project: { } project, Token: { } token, ExpiresAt: { } expiry }
            && expiry > Clock.GetUtcNow() ? new CliConnection(session.Server, project, token) : null;
    }

    public static ValueTask<CliConnectionResult> ResolveAsync(string? projectDirectory, bool interactive, CancellationToken ct,
        bool owner = false, bool optionalProject = false) =>
        ConnectAsync(projectDirectory, interactive && Program.Interactive(false), false, null, ct, owner: owner, optionalProject: optionalProject);

    internal static async ValueTask<CliConnectionResult> ConnectAsync(string? directory, bool interactive, bool login, string? url,
        CancellationToken ct, bool json = false, string? selected = null, bool owner = false, bool optionalProject = false)
    {
        if (EnvironmentConnection(owner, optionalProject) is { } configured)
        {
            if (login && !json && configured is CliConnection)
            {
                Console.WriteLine("Using environment credentials.");
            }
            return configured;
        }
        if (!login && !owner && Program.ReadEnv("TS_API_URL", "TS_URL", "TERRASCALE_URL", "TS_PROJECT_ID",
            "TERRASCALE_PROJECT_ID", "TS_API_KEY", "TS_KEY", "TERRASCALE_API_KEY") == null
            && Environment.GetEnvironmentVariable("ACTIONS_ID_TOKEN_REQUEST_URL") is { } requestUrl)
        {
            return await GitHubAsync(requestUrl, ct);
        }
        try
        {
            var path = LinkPath(directory);
            var link = url == null ? await ReadLinkAsync(path, ct) : null;
            if (Endpoint(url ?? link?.Endpoint ?? DefaultEndpoint) is not { } endpoint)
            {
                return InvalidEndpoint;
            }
            var store = new SessionStore(endpoint);
            if (link != null && !store.Trusted)
            {
                return Untrusted(endpoint);
            }
            if (link != null && !ValidProjectId(link.ProjectId))
            {
                return new CliAuthFailure("Invalid project ID. Run ts login --endpoint URL to link this folder again.", "invalid_project");
            }
            if (!interactive && (login ? selected == null : string.IsNullOrWhiteSpace(link?.ProjectId)))
            {
                return owner ? MissingOwner : Missing;
            }
            SessionResult result = Missing;
            if (!login || selected != null)
            {
                await using var lease = await store.LockAsync(ct);
                result = await LoadAsync(store, endpoint, ct);
            }
            if (interactive && result is CliAuthFailure { Code: "sign_in_required" })
            {
                result = await SignInAsync(endpoint, json, ct);
                if (result is Session approved)
                {
                    await using var lease = await store.LockAsync(ct);
                    await store.SaveAsync(approved);
                    if (url != null)
                    {
                        await store.TrustAsync(endpoint, ct);
                    }
                }
            }
            if (owner && result is CliAuthFailure { Code: "sign_in_required" })
            {
                return MissingOwner;
            }
            return await FinishAsync(result, login, link, endpoint, path, interactive, selected, ct);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return Unavailable;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return new CliAuthFailure("Check the project link and your TerraScale config folder, then run ts login.", "configuration");
        }
    }

    private static async ValueTask<CliConnectionResult> FinishAsync(SessionResult result, bool login, Link? link,
        Uri endpoint, string path, bool interactive, string? selected, CancellationToken ct) =>
        result switch
        {
            CliAuthFailure failure => failure,
            Session session when !login && link != null && !string.IsNullOrWhiteSpace(link.ProjectId)
                => new CliConnection(endpoint, link.ProjectId, session.AccessToken) { ProjectName = Clean(link.Name ?? "") },
            Session session => await PickAsync(endpoint, session.AccessToken, path, interactive, selected, ct),
        };

    private sealed record Profile(string Email);

    internal static async Task<string?> EmailAsync(CliConnection connection, CancellationToken ct)
    {
        try
        {
            using var request = Authorized(connection.Endpoint, "auth/me", connection.Token, HttpMethod.Get);
            using var response = await Client.SendAsync(request, ct);
            return response.IsSuccessStatusCode && await response.Content.ReadFromJsonAsync<Profile>(Program.CompactJson, ct) is { Email: { } email }
                ? Clean(email) : null;
        }
        catch (Exception error) when (error is HttpRequestException or JsonException || error is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private static HttpRequestMessage Authorized(Uri endpoint, string path, string token, HttpMethod method)
    {
        var request = new HttpRequestMessage(method, new Uri(endpoint, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private static async ValueTask<CliConnectionResult> PickAsync(Uri endpoint, string token, string path, bool interactive, string? selected, CancellationToken ct)
    {
        var projects = new List<Project>();
        string? cursor = null;
        do
        {
            var route = cursor == null ? "projects" : "projects?cursor=" + Uri.EscapeDataString(cursor);
            using var request = Authorized(endpoint, route, token, HttpMethod.Get);
            using var response = await Client.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode || await response.Content.ReadFromJsonAsync<Projects>(Program.CompactJson, ct) is not { Items: { } page } data
                || page.Any(item => !ValidProjectId(item.Id) || string.IsNullOrWhiteSpace(item.Name)))
            {
                return new CliAuthFailure("Could not list projects. Run ts login again.", "projects_failed");
            }
            projects.AddRange(page);
            cursor = data.NextCursor;
        }
        while (!string.IsNullOrEmpty(cursor));
        Project? project;
        if (selected != null)
        {
            project = projects.FirstOrDefault(item => item.Id == selected);
            if (project == null)
            {
                return new CliAuthFailure("Choose a project ID from your account.", "unknown_project");
            }
        }
        else if (!interactive && projects.Count != 1)
        {
            var target = endpoint.AbsoluteUri.TrimEnd('/') == DefaultEndpoint ? "" : $" --endpoint '{endpoint.AbsoluteUri.Replace("'", "%27", StringComparison.Ordinal)}'";
            WriteJson(new
            {
                signedIn = true,
                projects = projects.Select(item => new { item.Id, item.Name, command = $"ts login{target} --project {item.Id} --json" }),
                next = projects.Count == 0 ? $"Run ts login{target} in a terminal to create a project." : "Run the command for your project.",
            });
            return new CliAuthFailure("Select a project.", "selection_required");
        }
        else if (projects.Count == 0)
        {
            var suggested = Clean(new DirectoryInfo(Path.GetDirectoryName(Path.GetDirectoryName(path))!).Name);
            Console.Error.Write($"Name your first project [{suggested}]: ");
            if (await Task.Run(Console.ReadLine, ct).WaitAsync(ct) is not { } typed)
            {
                return new CliAuthFailure("Run ts login when you are ready to create a project.", "cancelled");
            }
            var name = string.IsNullOrWhiteSpace(typed) ? suggested : typed.Trim();
            using var create = Authorized(endpoint, "projects", token, HttpMethod.Post);
            create.Content = JsonContent.Create(new { name }, options: Program.CompactJson);
            using var created = await Client.SendAsync(create, ct);
            project = created.IsSuccessStatusCode ? await created.Content.ReadFromJsonAsync<Project>(Program.CompactJson, ct) : null;
        }
        else
        {
            var index = 0;
            if (projects.Count > 1)
            {
                Console.Error.WriteLine("Choose a project with ↑ or ↓ and press Enter.");
                while (true)
                {
                    var rows = Math.Min(projects.Count, Console.WindowHeight == 0 ? 12 : Math.Clamp(Console.WindowHeight - 3, 1, 12));
                    var width = Console.WindowWidth > 1 ? Console.WindowWidth - 1 : 80;
                    var start = Math.Clamp(index - rows / 2, 0, projects.Count - rows);
                    for (var i = start; i < start + rows; i++)
                    {
                        var line = $"{(i == index ? ">" : " ")} {Clean(projects[i].Name)} ({projects[i].Id})";
                        Console.Error.WriteLine(line[..Math.Min(line.Length, width)]);
                    }
                    while (!Console.KeyAvailable)
                    {
                        await Task.Delay(40, ct);
                    }
                    var key = Console.ReadKey(true).Key;
                    if (key == ConsoleKey.Enter)
                    {
                        break;
                    }
                    if (key == ConsoleKey.Escape)
                    {
                        return new CliAuthFailure("Project selection cancelled.", "cancelled");
                    }
                    if (key == ConsoleKey.UpArrow)
                    {
                        index = (index + projects.Count - 1) % projects.Count;
                    }
                    if (key == ConsoleKey.DownArrow)
                    {
                        index = (index + 1) % projects.Count;
                    }
                    if (!Console.IsErrorRedirected)
                    {
                        Console.Error.Write($"\e[{rows}A\e[J");
                    }
                }
            }
            project = projects[index];
        }
        if (project == null || string.IsNullOrWhiteSpace(project.Id) || string.IsNullOrWhiteSpace(project.Name))
        {
            return new CliAuthFailure("Could not link the project. Run ts login again.", "project_failed");
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await WriteAsync(path, JsonSerializer.Serialize(new Link(project.Id, project.Name, endpoint.AbsoluteUri), Program.CompactJson), ct);
        if (interactive)
        {
            Console.Error.WriteLine($"Linked to {Clean(project.Name)}.");
        }
        return new CliConnection(endpoint, project.Id, token) { ProjectName = Clean(project.Name) };
    }

    private static bool ValidProjectId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static CliAuthFailure Untrusted(Uri endpoint) =>
        new($"This folder uses {endpoint.AbsoluteUri}. To trust this server, run ts login --endpoint '{endpoint.AbsoluteUri.Replace("'", "%27", StringComparison.Ordinal)}'.", "untrusted_endpoint");

    private static string Clean(string value) => string.Concat(value.Where(c => !char.IsControl(c)));
}
