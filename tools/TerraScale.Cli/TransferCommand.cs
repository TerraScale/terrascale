using System.Globalization;
using System.Text;
using System.Text.Json;
using TerraScale;

namespace TerraScale.Cli;

internal static class TransferCommand
{
    private static readonly JsonSerializerOptions Pretty = new(Program.CompactJson) { WriteIndented = true };

    internal static int Help()
    {
        Console.WriteLine("""
            ts transfer list
            ts transfer start --to EMAIL --confirm NAME [--role leave|admin|member|viewer] [--note TEXT] [--code CODE]
            ts transfer show ID
            ts transfer review ID
            ts transfer accept ID --confirm NAME [--role leave|admin|member|viewer] [--new-name NAME] [--code CODE]
            ts transfer decline ID
            ts transfer cancel ID
            ts transfer access ID
            ts transfer access ID KIND ITEM keep|revoke|revoke-later [--at YYYY-MM-DD]

            start offers the project in TS_PROJECT_ID to another account. Nothing changes
            until the receiver accepts. The project then moves after a hold of 24 hours,
            or about a minute if you confirmed with a second factor and made no account
            change in the last 7 days. --role is what you keep after the move (default leave).
            start and accept ask for your password; pipe it with --password-stdin in scripts.
            access lists the keys, sign-in clients, webhooks, members and invites a received
            project still has, and keeps or revokes keys created by the previous owner.
            """);
        Console.WriteLine("Set TS_API_URL and TS_OWNER_TOKEN (a signed-in session). start also needs TS_PROJECT_ID. Add --json for compact output.");
        return 0;
    }

    internal static async Task<int> RunAsync(string[] args, CancellationToken ct)
    {
        if (args is [_] or [_, "help" or "--help" or "-h"])
        {
            return Help();
        }

        var action = args[1];
        var positionals = new List<string>(4);
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        var json = false;
        for (var i = 2; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg is "--help" or "-h")
            {
                return Help();
            }

            if (string.IsNullOrWhiteSpace(arg))
            {
                return Invalid(json);
            }

            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                positionals.Add(arg);
                continue;
            }

            Program.SplitOption(arg, out var flag, out var inlineValue);
            if (flag is "--json" or "--password-stdin")
            {
                if (inlineValue is not null || !options.TryAdd(flag, ""))
                {
                    return Invalid(json);
                }
                json |= flag == "--json";
                continue;
            }

            if (flag is not ("--to" or "--confirm" or "--role" or "--note" or "--code" or "--new-name" or "--at"))
            {
                return Invalid(json);
            }

            var value = inlineValue ?? (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? args[++i] : null);
            if (string.IsNullOrWhiteSpace(value) || !options.TryAdd(flag, value))
            {
                return Invalid(json);
            }
        }

        if (!TryReadSession(out var endpoint, out var token))
        {
            return Program.Error("Set TS_API_URL (HTTPS or loopback HTTP) and TS_OWNER_TOKEN.", json, "configuration");
        }

        using var client = new TerraScaleClient(new TerraScaleClientOptions { BaseUrl = endpoint, Token = token, MaxAttempts = 1 });
        var projects = client.Projects;
        try
        {
            return (action, positionals.Count) switch
            {
                ("list", 0) when Allowed(options) => Print(await projects.ListTransfersAsync(ct), json, PrintList),
                ("show", 1) when Allowed(options) => Print(await projects.GetTransferAsync(positionals[0], ct), json, PrintTransfer),
                ("review", 1) when Allowed(options) => Print(await projects.ReviewTransferAsync(positionals[0], ct), json, PrintReview),
                ("decline", 1) when Allowed(options) => Print(await projects.DeclineTransferAsync(positionals[0], ct), json, PrintEnded),
                ("cancel", 1) when Allowed(options) => Print(await projects.CancelTransferAsync(positionals[0], ct), json, PrintEnded),
                ("access", 1) when Allowed(options) => Print(await projects.ListInheritedAccessAsync(positionals[0], ct), json, PrintAccess),
                ("access", 4) when Allowed(options, "--at") => await ReviewAccessAsync(projects, positionals, options, json, ct),
                ("start", 0) when Allowed(options, "--to", "--confirm", "--role", "--note", "--code", "--password-stdin") => await StartAsync(projects, options, json, ct),
                ("accept", 1) when Allowed(options, "--confirm", "--role", "--new-name", "--code", "--password-stdin") => await AcceptAsync(projects, positionals[0], options, json, ct),
                (string, int) => Invalid(json),
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Program.Error("Canceled.", json, "canceled", exitCode: 130);
        }
    }

    private static async Task<int> StartAsync(ProjectsClient projects, Dictionary<string, string> options, bool json, CancellationToken ct)
    {
        var projectId = Program.ReadEnv("TS_PROJECT_ID", "TERRASCALE_PROJECT_ID");
        if (projectId is null)
        {
            return Program.Error("Set TS_PROJECT_ID to the project you want to offer.", json, "configuration");
        }

        if (!options.TryGetValue("--to", out var to) || !options.TryGetValue("--confirm", out var confirm))
        {
            return Program.Error("start needs --to EMAIL and --confirm with the project name. Run ts transfer help.", json, "invalid_arguments");
        }

        if (!ValidRole(options) || ReadPassword(options, json) is not { } password)
        {
            return Invalid(json);
        }

        var request = new StartProjectTransferRequest(projectId, to, confirm, options.GetValueOrDefault("--role"), options.GetValueOrDefault("--note"), password, options.GetValueOrDefault("--code"));
        return Print(await projects.StartTransferAsync(request, ct), json, PrintTransfer);
    }

    private static async Task<int> AcceptAsync(ProjectsClient projects, string transferId, Dictionary<string, string> options, bool json, CancellationToken ct)
    {
        if (!options.TryGetValue("--confirm", out var confirm))
        {
            return Program.Error("accept needs --confirm with the project name. Run ts transfer review ID first.", json, "invalid_arguments");
        }

        if (!ValidRole(options) || ReadPassword(options, json) is not { } password)
        {
            return Invalid(json);
        }

        var request = new AcceptProjectTransferRequest(confirm, options.GetValueOrDefault("--role"), options.GetValueOrDefault("--new-name"), password, options.GetValueOrDefault("--code"));
        return Print(await projects.AcceptTransferAsync(transferId, request, ct), json, PrintTransfer);
    }

    private static async Task<int> ReviewAccessAsync(ProjectsClient projects, List<string> positionals, Dictionary<string, string> options, bool json, CancellationToken ct)
    {
        var decision = positionals[3] switch
        {
            "keep" => InheritedAccessDecisions.Keep,
            "revoke" => InheritedAccessDecisions.Revoke,
            "revoke-later" => InheritedAccessDecisions.RevokeLater,
            string => null,
        };
        if (decision is null)
        {
            return Invalid(json);
        }

        DateTimeOffset? revokeAt = null;
        if (options.TryGetValue("--at", out var at))
        {
            if (decision != InheritedAccessDecisions.RevokeLater
                || !DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
            {
                return Invalid(json);
            }
            revokeAt = parsed;
        }
        else if (decision == InheritedAccessDecisions.RevokeLater)
        {
            return Program.Error("revoke-later needs --at YYYY-MM-DD, at most 30 days ahead.", json, "invalid_arguments");
        }

        var request = new ReviewInheritedAccessRequest(positionals[1], positionals[2], decision, revokeAt);
        return Print(await projects.ReviewInheritedAccessAsync(positionals[0], request, ct), json, PrintAccess);
    }

    private static bool Allowed(Dictionary<string, string> options, params ReadOnlySpan<string> extra)
    {
        foreach (var key in options.Keys)
        {
            if (key != "--json" && !extra.Contains(key))
            {
                return false;
            }
        }
        return true;
    }

    private static bool ValidRole(Dictionary<string, string> options) =>
        !options.TryGetValue("--role", out var role) || role is PreviousOwnerRoles.Leave or PreviousOwnerRoles.Admin or PreviousOwnerRoles.Member or PreviousOwnerRoles.Viewer;

    private static string? ReadPassword(Dictionary<string, string> options, bool json)
    {
        if (options.ContainsKey("--password-stdin"))
        {
            var line = Console.In.ReadLine();
            return string.IsNullOrEmpty(line) ? null : line;
        }

        if (Console.IsInputRedirected)
        {
            Program.Error("Pipe your password with --password-stdin when input is not a terminal.", json, "invalid_arguments");
            return null;
        }

        Console.Error.Write("Password: ");
        var password = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                break;
            }
            if (key.Key == ConsoleKey.Backspace)
            {
                if (password.Length > 0)
                {
                    password.Length--;
                }
                continue;
            }
            if (!char.IsControl(key.KeyChar))
            {
                password.Append(key.KeyChar);
            }
        }
        Console.Error.WriteLine();
        return password.Length == 0 ? null : password.ToString();
    }

    private static bool TryReadSession(out Uri endpoint, out string token)
    {
        var rawUrl = Program.ReadEnv("TS_API_URL", "TS_URL", "TERRASCALE_URL");
        token = Program.ReadEnv("TS_OWNER_TOKEN", "TERRASCALE_TOKEN") ?? "";
        if (rawUrl is null
            || !Uri.TryCreate(rawUrl, UriKind.Absolute, out var parsed)
            || (parsed.Scheme != Uri.UriSchemeHttps && !(parsed.IsLoopback && parsed.Scheme == Uri.UriSchemeHttp))
            || parsed.UserInfo.Length != 0 || parsed.Query.Length != 0 || parsed.Fragment.Length != 0
            || token.Length == 0 || token.Any(char.IsControl))
        {
            endpoint = new Uri("https://localhost/");
            return false;
        }

        endpoint = parsed;
        return true;
    }

    private static int Print(ProjectTransferOutcome outcome, bool json, Action<ProjectTransferInfo> human) => outcome switch
    {
        ProjectTransferInfo value => Write(value, json, human),
        ApiFailure failure => Fail(failure, json),
    };

    private static int Print(ListProjectTransfersOutcome outcome, bool json, Action<ProjectTransferList> human) => outcome switch
    {
        ProjectTransferList value => Write(value, json, human),
        ApiFailure failure => Fail(failure, json),
    };

    private static int Print(ReviewProjectTransferOutcome outcome, bool json, Action<ProjectTransferReview> human) => outcome switch
    {
        ProjectTransferReview value => Write(value, json, human),
        ApiFailure failure => Fail(failure, json),
    };

    private static int Print(EndProjectTransferOutcome outcome, bool json, Action<ProjectTransferEnded> human) => outcome switch
    {
        ProjectTransferEnded value => Write(value, json, human),
        ApiFailure failure => Fail(failure, json),
    };

    private static int Print(InheritedAccessOutcome outcome, bool json, Action<InheritedAccessInfo> human) => outcome switch
    {
        InheritedAccessInfo value => Write(value, json, human),
        ApiFailure failure => Fail(failure, json),
    };

    private static int Write<T>(T value, bool json, Action<T> human)
    {
        if (json)
        {
            Console.Out.WriteLine(JsonSerializer.Serialize(value, Program.CompactJson));
        }
        else
        {
            human(value);
        }
        return 0;
    }

    private static int Fail(ApiFailure failure, bool json) =>
        Program.Error(failure.OutcomeUnknown ? "The request outcome is unknown. Run ts transfer list before retrying." : failure.Message, json, failure.Code, failure.RequestId);

    private static int Invalid(bool json) => Program.Error("Check the arguments. Run ts transfer help.", json, "invalid_arguments");

    private static void PrintList(ProjectTransferList list)
    {
        if (list.Incoming.Count == 0 && list.Outgoing.Count == 0)
        {
            Console.WriteLine("No project transfers.");
            return;
        }

        foreach (var (title, items) in new[] { ("Offered to you", list.Incoming), ("Offered by you", list.Outgoing) })
        {
            if (items.Count == 0)
            {
                continue;
            }
            Console.WriteLine(title);
            foreach (var item in items)
            {
                var party = item.Direction == "incoming" ? $"from {item.FromName}" : $"to {item.ToEmail}";
                Console.WriteLine($"  {item.Id}  {item.ProjectName}  {party}  {Describe(item)}");
            }
        }
    }

    private static void PrintTransfer(ProjectTransferInfo item)
    {
        Console.WriteLine($"{item.ProjectName}  {Describe(item)}");
        Console.WriteLine($"Transfer  {item.Id}");
        Console.WriteLine($"From      {item.FromName}");
        Console.WriteLine($"To        {item.ToEmail}");
        if (item.Note is { Length: > 0 } note)
        {
            Console.WriteLine($"Note      {note}");
        }
    }

    private static void PrintReview(ProjectTransferReview review)
    {
        PrintTransfer(review.Transfer);
        var c = review.Contents;
        Console.WriteLine();
        Console.WriteLine($"Contents  {c.Databases} databases, {c.Buckets} buckets, {c.Apps} apps, {c.Members} members, {c.PendingInvites} pending invites, {c.ApiKeys} API keys, {c.Webhooks} webhooks, {c.OAuthClients} sign-in clients");
        Console.WriteLine($"Your plan {review.Fit.PlanName}: {(review.Fit.Fits ? "the project fits" : "the project does not fit yet")}");
        foreach (var blocker in review.Fit.Blockers)
        {
            Console.WriteLine($"  blocked  {blocker.Message}");
        }
        foreach (var warning in review.Fit.Warnings)
        {
            Console.WriteLine($"  note     {warning.Message}");
        }
        if (review.NameTaken)
        {
            Console.WriteLine($"You already have a project with this name. Accept with --new-name {review.SuggestedName}.");
        }
        Console.WriteLine(review.HoldHours == 0
            ? "After you accept, the project moves in about a minute."
            : $"After you accept, the project moves in {review.HoldHours} hours. The sender can cancel until then.");
    }

    private static void PrintEnded(ProjectTransferEnded ended) =>
        Console.WriteLine($"Transfer {ended.TransferId} is {ended.State}.");

    private static void PrintAccess(InheritedAccessInfo access)
    {
        Console.WriteLine($"Access left from {access.PreviousOwner}{(access.AllReviewed ? " (all reviewed)" : "")}");
        foreach (var item in access.Items)
        {
            var from = item.FromPreviousOwner ? "  from previous owner" : "";
            var decision = item.Decision is not { } chosen
                ? ""
                : chosen == InheritedAccessDecisions.RevokeLater && item.RevokeAt is { } at ? $"  revoked on {at:yyyy-MM-dd}" : $"  {chosen}";
            Console.WriteLine($"  {item.Kind,-13} {item.Id}  {item.Name}{from}{decision}");
        }
    }

    private static string Describe(ProjectTransferInfo item) => item.State switch
    {
        "pending" => $"waiting for an answer until {item.ExpiresAt:yyyy-MM-dd HH:mm} UTC",
        "accepting" => "being accepted",
        "scheduled" => $"moves at {item.SwitchAt:yyyy-MM-dd HH:mm} UTC",
        "completed" => $"moved on {item.SwitchedAt:yyyy-MM-dd}",
        string state => state,
    };
}
