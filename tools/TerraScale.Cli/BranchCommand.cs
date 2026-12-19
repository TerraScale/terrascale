using System.Text.Json;
using TerraScale.Sdk;

namespace TerraScale.Cli;

internal static class BranchCommand
{
    private const string Help = """
        TerraScale · Schema branches

        ts branch create TARGET --from SOURCE   Create a new database with SOURCE's schema
        ts branch diff TARGET --from SOURCE     Compare TARGET's schema with SOURCE's

        A branch is an ordinary database in the same project. Create copies collections,
        modes, fields, indexes and relationships, and uses SOURCE's regions. It never copies
        documents, files, users or sessions, never writes to SOURCE, and stops if TARGET
        already exists. Changes made in TARGET never reach SOURCE.

        Create checks both databases and the schema before writing, then compares the result
        with SOURCE. If a step fails, it lists the completed steps and keeps TARGET for review;
        delete it in the console when you no longer need it. Diff only reads: + is only in
        TARGET, - is only in SOURCE, ~ differs. Add --json for scripts. Set TS_API_URL,
        TS_PROJECT_ID and TS_API_KEY; create needs an admin key.
        """;

    private const string DatabaseNotFound = "database_not_found";

    private sealed record Step(string Kind, string Collection, string? Name);

    private sealed record CreateReport(
        string Source,
        string Target,
        bool Complete,
        bool DatabaseCreated,
        IReadOnlyList<string> Regions,
        int Collections,
        IReadOnlyList<Step> Steps,
        Step? FailedStep,
        string? Error,
        string? Code,
        IReadOnlyList<SchemaChange> Changes);

    private sealed record DiffReport(string Source, string Target, bool Identical, IReadOnlyList<SchemaChange> Changes);

    internal static async Task<int> RunAsync(string[] args, CancellationToken ct)
    {
        if (args.Length < 2 || args[1] is "help" or "--help" or "-h")
        {
            Console.WriteLine(Help);
            return 0;
        }

        var action = args[1];
        if (action is not ("create" or "diff"))
        {
            return Program.Error("Unknown branch command. Run ts branch help.", args.Skip(2).Any(static arg => arg == "--json"), "unknown_command");
        }

        string? target = null;
        string? source = null;
        var json = false;
        for (var i = 2; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg is "--help" or "-h")
            {
                Console.WriteLine(Help);
                return 0;
            }

            if (!arg.StartsWith('-') && target is null)
            {
                target = arg;
                continue;
            }

            Program.SplitOption(arg, out var flag, out var inlineValue);
            if (flag == "--json" && inlineValue is null && !json)
            {
                json = true;
            }
            else if (flag == "--from" && source is null)
            {
                if (inlineValue is { Length: > 0 })
                {
                    source = inlineValue;
                }
                else if (inlineValue is null && i + 1 < args.Length && !args[i + 1].StartsWith('-'))
                {
                    source = args[++i];
                }
                else
                {
                    return Program.Error($"Check argument '{arg}'. Run ts branch help.", args.Contains("--json", StringComparer.Ordinal));
                }
            }
            else
            {
                return Program.Error($"Check argument '{arg}'. Run ts branch help.", args.Contains("--json", StringComparer.Ordinal));
            }
        }

        if (target is null || source is null)
        {
            return Program.Error($"Run ts branch {action} TARGET --from SOURCE.", json);
        }

        if (!Engine.Identifiers.IsValidName(target) || !Engine.Identifiers.IsValidName(source))
        {
            return Program.Error("Use database names of lowercase letters, digits and underscores that start with a letter.", json);
        }

        if (string.Equals(target, source, StringComparison.Ordinal))
        {
            return Program.Error("Choose a TARGET that differs from SOURCE.", json);
        }

        if (!Program.TryReadRemote(out var endpoint, out var projectId, out var token))
        {
            return Program.Error("Set TS_API_URL (HTTPS or loopback HTTP), TS_PROJECT_ID and TS_API_KEY for remote commands.", json, "configuration");
        }

        using var client = new TerraScaleClient(endpoint, token);
        try
        {
            return action == "create"
                ? await CreateAsync(client, projectId, source, target, json, ct)
                : await DiffAsync(client, projectId, source, target, json, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Program.Error("Canceled.", json, "canceled", exitCode: 130);
        }
    }

    private static async Task<int> DiffAsync(TerraScaleClient client, string projectId, string source, string target, bool json, CancellationToken ct) =>
        await SchemaSnapshot.CaptureAsync(client.Database(projectId, source), ct) switch
        {
            IReadOnlyList<CreateCollectionRequest> before => await SchemaSnapshot.CaptureAsync(client.Database(projectId, target), ct) switch
            {
                IReadOnlyList<CreateCollectionRequest> after => WriteDiff(source, target, SchemaSnapshot.Diff(before, after), json),
                ApiFailure failure => Failure(failure, $"Could not read the schema of '{target}'", json),
            },
            ApiFailure failure => Failure(failure, $"Could not read the schema of '{source}'", json),
        };

    private static int WriteDiff(string source, string target, IReadOnlyList<SchemaChange> changes, bool json)
    {
        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(new DiffReport(source, target, changes.Count == 0, changes), SchemaCommand.FileJson));
            return 0;
        }

        Console.WriteLine($"Schema diff  {source} -> {target}");
        if (changes.Count == 0)
        {
            Console.WriteLine("No schema differences.");
            return 0;
        }

        foreach (var change in changes)
        {
            Console.WriteLine(SchemaSnapshot.Format(change));
        }

        Console.WriteLine($"{changes.Count} difference(s). Documents are not compared.");
        return 0;
    }

    private static async Task<int> CreateAsync(TerraScaleClient client, string projectId, string source, string target, bool json, CancellationToken ct) =>
        await client.Projects.GetDatabaseAsync(projectId, source, ct) switch
        {
            DatabaseDetails details => await client.Projects.GetDatabaseAsync(projectId, target, ct) switch
            {
                DatabaseDetails => Program.Error(
                    json
                        ? $"Database '{target}' already exists. ts branch create only creates new databases and never changes an existing one."
                        : $"Database '{target}' already exists. ts branch create only creates new databases and never changes an existing one. Choose another name, or run ts branch diff {target} --from {source}.",
                    json,
                    "target_exists"),
                ApiFailure failure when failure.Code == DatabaseNotFound => await CaptureAndCreateAsync(client, projectId, source, target, details.Regions, json, ct),
                ApiFailure failure => Failure(failure, $"Could not check whether '{target}' exists", json),
            },
            ApiFailure failure => Failure(failure, $"Could not read source database '{source}'", json),
        };

    private static async Task<int> CaptureAndCreateAsync(
        TerraScaleClient client,
        string projectId,
        string source,
        string target,
        IReadOnlyList<string> regions,
        bool json,
        CancellationToken ct) =>
        await SchemaSnapshot.CaptureAsync(client.Database(projectId, source), ct) switch
        {
            IReadOnlyList<CreateCollectionRequest> schema => SchemaSnapshot.OrderForCreate(schema) switch
            {
                IReadOnlyList<CreateCollectionRequest> ordered => await client.Projects.CreateDatabaseAsync(projectId, target, regions.Count > 0 ? regions : null, ct) switch
                {
                    DatabaseInfo database => await ApplyAsync(
                        client.Database(projectId, target),
                        ordered,
                        new CreateReport(source, target, false, true, database.Regions, schema.Count, [], null, null, null, []),
                        json,
                        ct),
                    ApiFailure failure => Failure(failure, CreateFailureContext(failure, source, target), json),
                },
                string cycle => Program.Error($"{cycle} Nothing was created.", json, "schema_cycle"),
            },
            ApiFailure failure => Failure(failure, $"Could not read the schema of '{source}'", json),
        };

    private static string CreateFailureContext(ApiFailure failure, string source, string target) =>
        failure.Code == ApiErrorCodes.Conflict
            ? $"Database '{target}' already exists. Nothing was changed"
            : failure.OutcomeUnknown
                ? $"The request to create '{target}' may have succeeded. Run ts branch diff {target} --from {source} to check"
                : $"Could not create '{target}'. Nothing was changed";

    private static async Task<int> ApplyAsync(DatabaseClient database, IReadOnlyList<CreateCollectionRequest> ordered, CreateReport report, bool json, CancellationToken ct)
    {
        var steps = new List<Step>();
        try
        {
            foreach (var collection in ordered)
            {
                var step = new Step("collection", collection.Name, null);
                var failed = await database.CreateCollectionAsync(collection with { Relations = null }, ct) switch
                {
                    CollectionDefinition => (ApiFailure?)null,
                    ApiFailure error => error,
                };
                if (failed is { } failure)
                {
                    return Partial(report with { Steps = [.. steps], FailedStep = step, Error = failure.Message, Code = failure.Code }, json);
                }

                steps.Add(step);
            }

            foreach (var collection in ordered)
            {
                foreach (var relation in collection.Relations ?? [])
                {
                    var step = new Step("relation", collection.Name, relation.Name);
                    var failed = await database.AddRelationAsync(collection.Name, relation, ct) switch
                    {
                        CollectionDefinition => (ApiFailure?)null,
                        ApiFailure error => error,
                    };
                    if (failed is { } failure)
                    {
                        return Partial(report with { Steps = [.. steps], FailedStep = step, Error = failure.Message, Code = failure.Code }, json);
                    }

                    steps.Add(step);
                }
            }

            return await VerifyAsync(database, ordered, report with { Steps = [.. steps] }, json, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Partial(report with { Steps = [.. steps], Error = "Canceled.", Code = "canceled" }, json, exitCode: 130);
        }
    }

    private static async Task<int> VerifyAsync(DatabaseClient database, IReadOnlyList<CreateCollectionRequest> schema, CreateReport report, bool json, CancellationToken ct) =>
        await SchemaSnapshot.CaptureAsync(database, ct) switch
        {
            IReadOnlyList<CreateCollectionRequest> actual => SchemaSnapshot.Diff(schema, actual) switch
            {
                { Count: 0 } => Complete(report with { Complete = true }, json),
                IReadOnlyList<SchemaChange> changes => Partial(report with { Error = "The new schema differs from the source.", Code = "schema_mismatch", Changes = changes }, json),
            },
            ApiFailure failure => Partial(report with { Error = $"The new schema could not be checked: {failure.Message}", Code = failure.Code }, json),
        };

    private static int Complete(CreateReport done, bool json)
    {
        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(done, SchemaCommand.FileJson));
            return 0;
        }

        Console.WriteLine($"Created '{done.Target}' from '{done.Source}' with {done.Collections} collection(s) in {Regions(done.Regions)}.");
        Console.WriteLine("Schema only: documents, files, users and sessions were not copied.");
        Console.WriteLine($"Run ts branch diff {done.Target} --from {done.Source} to compare after you change it.");
        return 0;
    }

    private static int Partial(CreateReport report, bool json, int exitCode = 1)
    {
        if (json)
        {
            Console.Error.WriteLine(JsonSerializer.Serialize(report, Program.CompactJson));
            return exitCode;
        }

        Console.Error.WriteLine($"Branch '{report.Target}' is incomplete: {report.Error}");
        if (report.FailedStep is { } failed)
        {
            Console.Error.WriteLine($"  failed: {Describe(failed)}");
        }

        Console.Error.WriteLine($"  completed {report.Steps.Count} step(s):");
        foreach (var step in report.Steps)
        {
            Console.Error.WriteLine($"    {Describe(step)}");
        }

        foreach (var change in report.Changes)
        {
            Console.Error.WriteLine($"  {SchemaSnapshot.Format(change)}");
        }

        Console.Error.WriteLine($"Database '{report.Target}' was created and kept for review; '{report.Source}' was not changed.");
        Console.Error.WriteLine($"Run ts branch diff {report.Target} --from {report.Source}, then delete '{report.Target}' in the console before retrying.");
        return exitCode;
    }

    private static string Describe(Step step) =>
        step.Name is null ? $"create collection '{step.Collection}'" : $"add {step.Kind} '{step.Collection}.{step.Name}'";

    private static string Regions(IReadOnlyList<string> regions) =>
        regions.Count == 0 ? "the default region" : string.Join(", ", regions);

    private static int Failure(ApiFailure failure, string context, bool json)
    {
        var message = failure.Code == DatabaseNotFound ? $"{context}: the database does not exist." : $"{context}: {failure.Message}";
        return Program.Error(message, json, failure.Code, failure.RequestId);
    }
}
