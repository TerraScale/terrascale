using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using TerraScale.Sdk;

namespace TerraScale.Cli;

internal static class SchemaCommand
{
    internal const string DefaultFile = "terrascale.schema.json";

    private const int MaxListPages = 50;

    private const string Help = """
        TerraScale · Schema templates

        ts schema generate --preset NAME [--out FILE]   Start a template from a preset
        ts schema generate --from DATABASE [--out FILE] Capture an existing database's schema
        ts schema publish [FILE]                        Publish the file as an immutable version
        ts schema list                                  List published template versions
        ts schema preview [FILE] --database NAME ...    Show the changes for each database
        ts schema apply [FILE] --database NAME ... --yes
                                                        Apply additive changes to each database
        ts schema types [FILE] [--out schema.ts] [--force]
                                                        Write a typed TypeScript SDK module

        Keep FILE (default terrascale.schema.json) in version control. It uses the same JSON
        as the API: {"name", "version", "collections"}. Bump version before publishing a
        changed file; published versions never change. Generate accepts --name TEMPLATE,
        --version N and --force to replace FILE. Presets: workspace, notes.

        Preview never writes and skips databases that are not loaded. Apply adds collections,
        fields, indexes and relationships, blocks destructive or incompatible changes for
        review, and defers databases that were never written until their first write. Re-run
        apply to retry failures; completed databases are skipped. Each run takes 1 to 25
        databases. Add --json for scripts. Set TS_API_URL, TS_PROJECT_ID and TS_API_KEY.
        """;

    internal static readonly JsonSerializerOptions FileJson = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        MaxDepth = 64,
    };

    internal static async Task<int> RunAsync(string[] args, CancellationToken ct)
    {
        if (args.Length < 2 || args[1] is "help" or "--help" or "-h")
        {
            Console.WriteLine(Help);
            return 0;
        }

        var action = args[1];
        if (action == "types")
        {
            return await SchemaTypes.RunAsync(args, ct);
        }

        if (action is not ("generate" or "publish" or "list" or "preview" or "apply"))
        {
            return Program.Error("Unknown schema command. Run ts schema help.", args.Skip(2).Any(static arg => arg == "--json"), "unknown_command");
        }

        string? file = null;
        var databases = new List<string>();
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 2; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg is "--help" or "-h")
            {
                Console.WriteLine(Help);
                return 0;
            }

            if (!arg.StartsWith('-') && file is null && action is "publish" or "preview" or "apply")
            {
                file = arg;
                continue;
            }

            Program.SplitOption(arg, out var flag, out var inlineValue);
            var toggle = flag == "--json"
                || (flag == "--yes" && action == "apply")
                || (flag == "--force" && action == "generate");
            var valued = (flag is "--preset" or "--from" or "--out" or "--name" or "--version" && action == "generate")
                || (flag == "--database" && action is "preview" or "apply");
            if (toggle)
            {
                if (inlineValue is not null || !options.TryAdd(flag, ""))
                {
                    return Program.Error($"Check argument '{arg}'. Run ts schema help.", args.Contains("--json", StringComparer.Ordinal));
                }
                continue;
            }

            if (!valued)
            {
                return Program.Error($"Check argument '{arg}'. Run ts schema help.", args.Contains("--json", StringComparer.Ordinal));
            }

            string value;
            if (inlineValue is not null)
            {
                if (inlineValue.Length == 0)
                {
                    return Program.Error($"Option '{flag}' requires a value. Run ts schema help.", args.Contains("--json", StringComparer.Ordinal));
                }
                value = inlineValue;
            }
            else
            {
                if (i + 1 >= args.Length || args[i + 1].StartsWith('-'))
                {
                    return Program.Error($"Check argument '{arg}'. Run ts schema help.", args.Contains("--json", StringComparer.Ordinal));
                }
                value = args[++i];
            }

            if (flag == "--database")
            {
                databases.Add(value);
                continue;
            }

            if (!options.TryAdd(flag, value))
            {
                return Program.Error($"Use '{flag}' once. Run ts schema help.", args.Contains("--json", StringComparer.Ordinal));
            }
        }

        var json = options.ContainsKey("--json");
        if (action == "generate")
        {
            var hasPreset = options.TryGetValue("--preset", out var preset);
            var hasFrom = options.ContainsKey("--from");
            if (hasPreset && hasFrom)
            {
                return Program.Error("Choose either --preset or --from, not both.", json);
            }
            if (hasPreset)
            {
                return await GenerateAsync(SchemaPresets.Create(preset!), options, json, ct);
            }
            if (!hasFrom)
            {
                return Program.Error("Use generate with --preset NAME or --from DATABASE.", json);
            }
        }

        if (action == "apply" && !options.ContainsKey("--yes"))
        {
            return Program.Error("Apply changes database schemas. Run ts schema preview first, then add --yes.", json);
        }

        if (action is "preview" or "apply" && databases.Count is 0 or > 25)
        {
            return Program.Error("List 1 to 25 databases with --database NAME.", json);
        }

        if (!Program.TryReadRemote(out var endpoint, out var projectId, out var token))
        {
            return Program.Error("Set TS_API_URL (HTTPS or loopback HTTP), TS_PROJECT_ID and TS_API_KEY for remote commands.", json, "configuration");
        }

        using var client = new TerraScaleClient(endpoint, token);
        var tenancy = client.Tenancy(projectId);
        try
        {
            return action switch
            {
                "generate" when options.TryGetValue("--from", out var database) =>
                    await GenerateAsync(await CaptureAsync(client, projectId, database, ct), options, json, ct),
                "generate" => Program.Error("Use generate with --preset NAME or --from DATABASE.", json),
                "list" => await ListAsync(tenancy, json, ct),
                "publish" => await ReadAsync(file ?? DefaultFile, ct) switch
                {
                    { Template: { } template } => Publish(await tenancy.CreateSchemaTemplateAsync(template, ct), json),
                    { Error: var readError } => Program.Error(readError!, json),
                },
                string => await RolloutAsync(tenancy, file ?? DefaultFile, databases, action == "preview", json, ct),
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Program.Error("Canceled. Run ts schema preview to check each database before retrying.", json, "canceled", exitCode: 130);
        }
    }

    private static async Task<int> RolloutAsync(TenancyClient tenancy, string path, IReadOnlyList<string> databases, bool preview, bool json, CancellationToken ct)
    {
        var loaded = await ReadAsync(path, ct);
        if (loaded.Template is not { } template)
        {
            return Program.Error(loaded.Error!, json);
        }

        var request = new SchemaRolloutRequest(template.Name, template.Version, databases, preview);
        return await tenancy.RolloutSchemaAsync(request, ct) switch
        {
            SchemaRolloutResult result => WriteRollout(result, template, preview, json),
            ApiFailure failure => Failure(failure, preview ? "preview" : "apply", json),
        };
    }

    private readonly record struct Captured(SchemaTemplateRequest? Template, string? Error);

    private static async Task<Captured> CaptureAsync(TerraScaleClient client, string projectId, string database, CancellationToken ct) =>
        await SchemaSnapshot.CaptureAsync(client.Database(projectId, database), ct) switch
        {
            IReadOnlyList<CreateCollectionRequest> collections when collections.Count > 0 => new Captured(new SchemaTemplateRequest("app", 1, collections), null),
            IReadOnlyList<CreateCollectionRequest> => new Captured(null, $"Database '{database}' has no collections to capture."),
            ApiFailure failure => new Captured(null, failure.Message),
        };

    private static Task<int> GenerateAsync(SchemaTemplateRequest? preset, Dictionary<string, string> options, bool json, CancellationToken ct) =>
        preset is null
            ? Task.FromResult(Program.Error($"Unknown preset. Choose one of: {string.Join(", ", SchemaPresets.Names)}.", json))
            : GenerateAsync(new Captured(preset, null), options, json, ct);

    private static async Task<int> GenerateAsync(Captured captured, Dictionary<string, string> options, bool json, CancellationToken ct)
    {
        if (captured.Template is not { } template)
        {
            return Program.Error(captured.Error ?? "The template could not be generated.", json);
        }

        if (options.TryGetValue("--name", out var name))
        {
            if (!Engine.Identifiers.IsValidName(name))
            {
                return Program.Error("Use a template name of lowercase letters, digits and underscores that starts with a letter.", json);
            }

            template = template with { Name = name };
        }

        if (options.TryGetValue("--version", out var versionText))
        {
            if (!int.TryParse(versionText, NumberStyles.None, CultureInfo.InvariantCulture, out var version) || version is < 1 or > 1_000_000)
            {
                return Program.Error("Use --version with a whole number from 1 to 1000000.", json);
            }

            template = template with { Version = version };
        }

        var path = Path.GetFullPath(options.GetValueOrDefault("--out", DefaultFile));
        if (File.Exists(path) && !options.ContainsKey("--force"))
        {
            return Program.Error($"{path} already exists. Add --force to replace it.", json);
        }

        var text = JsonSerializer.Serialize(template, FileJson) + Environment.NewLine;
        await File.WriteAllTextAsync(path, text, ct);
        Console.WriteLine(json
            ? JsonSerializer.Serialize(new { file = path, template.Name, template.Version, collections = template.Collections.Count }, FileJson)
            : $"Wrote {path}  {template.Name} v{template.Version}  {template.Collections.Count} collection(s)");
        return 0;
    }

    private static async Task<Captured> ReadAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path))
        {
            return new Captured(null, $"Write a template to {path} with ts schema generate first.");
        }

        SchemaTemplateRequest? template;
        try
        {
            await using var stream = File.OpenRead(path);
            template = await JsonSerializer.DeserializeAsync<SchemaTemplateRequest>(stream, FileJson, ct);
        }
        catch (JsonException error)
        {
            return new Captured(null, $"{path} is not valid JSON: {error.Message}");
        }

        if (template is null)
        {
            return new Captured(null, $"{path} is not a valid schema template.");
        }

        if (SchemaTypes.Validate(template) is { } validationError)
        {
            return new Captured(null, $"{path}: {validationError}");
        }

        return new Captured(template, null);
    }

    private static int Publish(CreateSchemaTemplateOutcome outcome, bool json) =>
        outcome switch
        {
            SchemaTemplateInfo info => Write(
                json,
                info,
                $"Published {info.Name} v{info.Version}  {info.Collections.Count} collection(s)  {info.CreatedAt:u}"),
            ApiFailure failure => Failure(failure, "publish", json),
        };

    private static async Task<int> ListAsync(TenancyClient tenancy, bool json, CancellationToken ct)
    {
        var items = new List<SchemaTemplateInfo>();
        string? cursor = null;
        for (var page = 0; page < MaxListPages; page++)
        {
            var listed = await tenancy.ListSchemaTemplatesAsync(new PageOptions(Cursor: cursor), ct);
            var exit = listed switch
            {
                SchemaTemplateList list => Collect(items, list, out cursor),
                ApiFailure failure => Failure(failure, "list", json),
            };
            if (exit != 0)
            {
                return exit;
            }

            if (cursor is null)
            {
                break;
            }
        }

        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(new SchemaTemplateList(items, cursor), FileJson));
            return 0;
        }

        if (items.Count == 0)
        {
            Console.WriteLine("No schema templates published.");
            return 0;
        }

        Console.WriteLine("NAME\tVERSION\tCOLLECTIONS\tPUBLISHED");
        foreach (var item in items)
        {
            Console.WriteLine($"{item.Name}\t{item.Version}\t{item.Collections.Count}\t{item.CreatedAt:u}");
        }

        return 0;
    }

    private static int Collect(List<SchemaTemplateInfo> items, SchemaTemplateList list, out string? cursor)
    {
        items.AddRange(list.Items);
        cursor = list.NextCursor;
        return 0;
    }

    private static int WriteRollout(SchemaRolloutResult result, SchemaTemplateRequest template, bool preview, bool json)
    {
        var failed = result.Items.Any(static item => item.State is "failed" or "blocked");
        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(result, FileJson));
            return failed ? 1 : 0;
        }

        Console.WriteLine($"{(preview ? "Preview" : "Apply")} {template.Name} v{template.Version}");
        foreach (var item in result.Items)
        {
            Console.WriteLine($"{item.Database}\t{item.State}");
            foreach (var change in item.Changes)
            {
                Console.WriteLine($"  {change}");
            }

            if (item.Error is { Length: > 0 } error)
            {
                Console.WriteLine($"  error: {error}");
            }
        }

        if (preview && !failed && result.Items.Any(static item => item.State == "planned"))
        {
            Console.WriteLine("Run ts schema apply with the same databases and --yes to apply the planned changes.");
        }

        return failed ? 1 : 0;
    }

    private static int Write<T>(bool json, T value, string text)
    {
        Console.WriteLine(json ? JsonSerializer.Serialize(value, FileJson) : text);
        return 0;
    }

    private static int Failure(ApiFailure failure, string command, bool json)
    {
        var message = failure.Code switch
        {
            "schema_template_not_found" => "That template version is not published. Run ts schema publish first.",
            "schema_template_immutable" => "That version is already published with different collections. Bump version in the file and publish again.",
            "feature_disabled" => "Schema templates are disabled for this account.",
            "validation_error" => $"The template or request is invalid: {failure.Message}",
            string => failure.Message,
        };
        if (failure.OutcomeUnknown && command == "apply")
        {
            message = "The rollout may have run. Run ts schema preview to check, then apply again; completed databases are skipped.";
        }

        return Program.Error(message, json, failure.Code, failure.RequestId);
    }
}
