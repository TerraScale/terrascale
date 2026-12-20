using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Hosting;

namespace TerraScale.Cli;

internal static class MigrateCommand
{
    private const string Help = """
        TerraScale · Database migration

        ts migrate firebase FILE --database NAME [options]
        ts migrate supabase PATH --database NAME [options]
        ts migrate turso FILE --database NAME [options]

        Sources
          firebase FILE         Stream a Firebase Realtime Database JSON export
          supabase PATH         Stream a Supabase table .csv file or folder of .csv files
          turso FILE            Stream a local Turso database export file (read-only)

        Options
          --database NAME       Target TerraScale database (required unless --dry-run)
          --collection NAME     Override collection name (single target only)
          --only A,B,C          Migrate only the listed source paths, CSV files or tables
          --id-field FIELD      Use FIELD as the source document ID (error if missing/empty)
          --batch-size N        Documents per atomic transaction (1-250, default 100)
          --mode upsert|insert  Write mode (default: upsert for idempotent re-runs)
          --delimiter CHAR      CSV delimiter for supabase (default: ,; supports , ; | tab)
          --parse-values        Parse booleans, numbers and JSON objects/arrays in CSV cells
          --dry-run             Validate, stream and plan locally without writing data
          --json                Print structured JSON output

        Environment (required unless --dry-run)
          TS_API_URL            TerraScale API endpoint (HTTPS or loopback HTTP)
          TS_API_KEY            Project API key (infers project if TS_PROJECT_ID is unset)
          TS_PROJECT_ID         Optional explicit project ID

        Defaults and IDs
          Collections are created automatically in Schemaless mode if missing.
          Databases are created automatically if missing. Document IDs are deterministic:
          Valid [A-Za-z0-9_-]{1,128} keys are kept verbatim except for the reserved
          __ts_id_ and __ts_row_ prefixes used for normalized and missing IDs. Other keys
          and composite primary keys use a sanitized prefix plus a SHA-256 suffix.
          When another key identifies a document, id is imported as source_id.
          Rename an existing source_id field first to avoid a duplicate field.

        Examples
          ts migrate firebase rtdb-export.json --database app_db --dry-run
          ts migrate supabase ./exports --database app_db --parse-values
          ts migrate turso replica.db --database app_db --only users,orders
        """;

    internal static int WriteHelp()
    {
        Console.WriteLine(Help);
        return 0;
    }

    internal static async Task<int> RunAsync(string[] args, CancellationToken ct) =>
        ParseArgs(args) switch
        {
            MigrationHelpRequest => WriteHelp(),
            MigrationError parseError => WriteError(parseError, HasJsonFlag(args)),
            MigrationOptions options => await ExecuteAsync(options, ct) switch
            {
                MigrationReport report => WriteReport(report, options.JsonOutput),
                MigrationError runError => WriteError(runError, options.JsonOutput),
            },
        };

    private static async Task<MigrationRunOutcome> ExecuteAsync(MigrationOptions options, CancellationToken ct)
    {
        using var sink = new MigrationSink(options);
        try
        {
            var step = options.Source switch
            {
                MigrationSource.Firebase => await FirebaseImporter.ImportAsync(options, sink, ct),
                MigrationSource.Supabase => await SupabaseCsvImporter.ImportAsync(options, sink, ct),
                MigrationSource.Turso => await TursoSqliteImporter.ImportAsync(options, sink, ct),
                _ => new MigrationError("Unsupported migration source."),
            };

            return step switch
            {
                MigrationSuccess => sink.BuildReport(),
                MigrationError error => error,
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            var message = options.DryRun
                ? "Dry run canceled."
                : options.Mode == MigrationWriteMode.Upsert
                    ? "Migration canceled. Because upsert mode uses deterministic IDs, re-running this command is safe."
                    : "Migration canceled. Check destination data or re-run with --mode upsert.";
            return new MigrationError(message, 130, "canceled");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new MigrationError($"I/O error reading '{options.InputPath}': {error.Message}");
        }
    }

    private static MigrateArgsOutcome ParseArgs(string[] args)
    {
        if (args.Length <= 1 || args[1] is "help" or "--help" or "-h")
        {
            return new MigrationHelpRequest();
        }

        var positional = new List<string>(2);
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 1; i < args.Length; i++)
        {
            var token = args[i];
            if (token is "--help" or "-h")
            {
                return new MigrationHelpRequest();
            }

            if (!token.StartsWith('-'))
            {
                if (positional.Count >= 2)
                {
                    return new MigrationError($"Unexpected argument '{token}'. Run ts migrate --help.");
                }
                positional.Add(token);
                continue;
            }

            Program.SplitOption(token, out var flag, out var inlineValue);
            var isToggle = flag is "--dry-run" or "--json" or "--parse-values";
            var isValued = flag is "--database" or "--collection" or "--only" or "--id-field" or "--batch-size" or "--mode" or "--delimiter";
            if (!isToggle && !isValued)
            {
                return new MigrationError($"Unknown option '{token}'. Run ts migrate --help.");
            }

            if (isValued)
            {
                string value;
                if (inlineValue is not null)
                {
                    if (inlineValue.Length == 0)
                    {
                        return new MigrationError($"Option '{flag}' requires a value. Run ts migrate --help.");
                    }
                    value = inlineValue;
                }
                else
                {
                    if (i + 1 >= args.Length)
                    {
                        return new MigrationError($"Option '{flag}' requires a value. Run ts migrate --help.");
                    }
                    value = args[++i];
                    if (value.StartsWith('-') && flag != "--delimiter")
                    {
                        return new MigrationError($"Option '{flag}' requires a value, got '{value}'. Run ts migrate --help.");
                    }
                }
                if (!options.TryAdd(flag, value))
                {
                    return new MigrationError($"Duplicate option '{flag}'. Run ts migrate --help.");
                }
            }
            else if (inlineValue is not null)
            {
                return new MigrationError($"Option '{flag}' does not accept a value. Run ts migrate --help.");
            }
            else if (!options.TryAdd(flag, string.Empty))
            {
                return new MigrationError($"Duplicate option '{flag}'. Run ts migrate --help.");
            }
        }

        if (positional.Count < 2)
        {
            return new MigrationError("Use ts migrate <firebase|supabase|turso> <path> [--database NAME] [--dry-run]. Run ts migrate --help.");
        }

        MigrationSource source;
        switch (positional[0].ToLowerInvariant())
        {
            case "firebase":
                source = MigrationSource.Firebase;
                break;
            case "supabase":
                source = MigrationSource.Supabase;
                break;
            case "turso":
                source = MigrationSource.Turso;
                break;
            default:
                return new MigrationError($"Unknown migration source '{positional[0]}'. Choose firebase, supabase or turso.");
        }

        var inputPath = positional[1];
        var dryRun = options.ContainsKey("--dry-run");
        var jsonOutput = options.ContainsKey("--json");
        var parseCsvValues = options.ContainsKey("--parse-values");

        if (parseCsvValues && source != MigrationSource.Supabase)
        {
            return new MigrationError("--parse-values is only supported with the supabase CSV source.");
        }

        var delimiter = ',';
        if (options.TryGetValue("--delimiter", out var rawDelimiter))
        {
            if (source != MigrationSource.Supabase)
            {
                return new MigrationError("--delimiter is only supported with the supabase CSV source.");
            }
            delimiter = rawDelimiter switch
            {
                "," => ',',
                ";" => ';',
                "|" => '|',
                "tab" or "\\t" or "\t" => '\t',
                _ => '\0',
            };
            if (delimiter == '\0')
            {
                return new MigrationError($"Unsupported CSV delimiter '{rawDelimiter}'. Use ',', ';', '|' or 'tab'.");
            }
        }

        var database = options.GetValueOrDefault("--database");
        if (database is not null && !Identifiers.IsValidName(database))
        {
            return new MigrationError("Database name must use 1-63 lowercase letters, digits or underscores starting with a letter.");
        }
        if (!dryRun && database is null)
        {
            return new MigrationError("Specify --database NAME, or pass --dry-run to validate locally without writing.");
        }

        var collection = options.GetValueOrDefault("--collection");
        if (collection is not null && !Identifiers.IsValidName(collection))
        {
            return new MigrationError("Collection name must use 1-63 lowercase letters, digits or underscores starting with a letter.");
        }

        HashSet<string>? only = null;
        if (options.TryGetValue("--only", out var rawOnly))
        {
            only = new HashSet<string>(StringComparer.Ordinal);
            foreach (var segment in rawOnly.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                only.Add(segment);
            }
            if (only.Count == 0)
            {
                return new MigrationError("Use --only followed by a comma-separated list of source names.");
            }
        }

        var idField = options.GetValueOrDefault("--id-field");
        if (idField is not null && string.IsNullOrWhiteSpace(idField))
        {
            return new MigrationError("Use --id-field followed by a non-empty column or property name.");
        }

        var batchSize = MigrationLimits.DefaultBatchSize;
        if (options.TryGetValue("--batch-size", out var rawBatchSize))
        {
            if (!int.TryParse(rawBatchSize, NumberStyles.None, CultureInfo.InvariantCulture, out batchSize)
                || batchSize < 1
                || batchSize > MigrationLimits.MaxBatchSize)
            {
                return new MigrationError($"Use --batch-size between 1 and {MigrationLimits.MaxBatchSize}.");
            }
        }

        var mode = MigrationWriteMode.Upsert;
        if (options.TryGetValue("--mode", out var rawMode))
        {
            switch (rawMode.ToLowerInvariant())
            {
                case "upsert":
                    mode = MigrationWriteMode.Upsert;
                    break;
                case "insert":
                    mode = MigrationWriteMode.Insert;
                    break;
                default:
                    return new MigrationError($"Unknown --mode '{rawMode}'. Choose upsert or insert.");
            }
        }

        MigrationRemoteConfig? remote = null;
        if (!dryRun)
        {
            var rawUrl = Program.ReadEnv("TS_API_URL", "TS_URL", "TERRASCALE_URL");
            var token = Program.ReadEnv("TS_API_KEY", "TS_KEY", "TERRASCALE_API_KEY");
            var projectId = Program.ReadEnv("TS_PROJECT_ID", "TERRASCALE_PROJECT_ID");
            if (rawUrl is null
                || !Uri.TryCreate(rawUrl, UriKind.Absolute, out var endpoint)
                || (endpoint.Scheme != Uri.UriSchemeHttps && !(endpoint.IsLoopback && endpoint.Scheme == Uri.UriSchemeHttp))
                || endpoint.UserInfo.Length != 0
                || endpoint.Query.Length != 0
                || endpoint.Fragment.Length != 0
                || token is null
                || Program.HasControlChars(token)
                || (projectId is not null && Program.HasControlChars(projectId)))
            {
                return new MigrationError(
                    "Set TS_API_URL (HTTPS or loopback HTTP) and TS_API_KEY (and optionally TS_PROJECT_ID), or use --dry-run.",
                    Code: "configuration");
            }

            remote = new MigrationRemoteConfig(endpoint, projectId, token);
        }

        return new MigrationOptions(
            source,
            inputPath,
            database,
            collection,
            only,
            idField,
            batchSize,
            mode,
            dryRun,
            jsonOutput,
            delimiter,
            parseCsvValues,
            remote);
    }

    private static int WriteReport(MigrationReport report, bool json)
    {
        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(report, HostingJson.Options));
            return 0;
        }

        var sourceLabel = report.Source.ToString().ToLowerInvariant();
        var modeLabel = report.Mode.ToString().ToLowerInvariant();
        var heading = report.DryRun
            ? $"Dry run complete ({sourceLabel}) — no data written"
            : $"Migration complete ({sourceLabel})";
        Console.WriteLine(heading);
        Console.WriteLine($"Source       {report.InputPath}");
        if (report.Database is { } db)
        {
            var dbState = report.DryRun ? "validated" : (report.DatabaseCreated ? "created" : "existing");
            Console.WriteLine($"Database     {db} ({dbState})");
        }
        Console.WriteLine($"Mode         {modeLabel} (batch size {report.BatchSize})");

        var createdCollections = report.Collections.Count(static c => c.Created);
        var collectionSummary = report.DryRun
            ? report.Collections.Count.ToString(CultureInfo.InvariantCulture)
            : $"{report.Collections.Count} ({createdCollections} created)";
        Console.WriteLine($"Collections  {collectionSummary}");
        Console.WriteLine($"Documents    {report.TotalDocuments} ({report.TotalBatches} batches, {FormatBytes(report.TotalBytes)}, {report.ElapsedMilliseconds} ms)");

        if (report.Collections.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("COLLECTION\tSOURCE\tDOCUMENTS\tBATCHES\tNORMALIZED_IDS\tSAMPLE_IDS");
            foreach (var item in report.Collections)
            {
                var samples = item.SampleIds.Count > 0 ? string.Join(", ", item.SampleIds) : "-";
                Console.WriteLine(
                    $"{item.Collection}\t{item.SourceName}\t{item.Documents}\t{item.Batches}\t{item.NormalizedIds}\t{samples}");
            }
        }

        var skippedNulls = report.Collections.Sum(static c => c.SkippedNulls);
        var wrappedScalars = report.Collections.Sum(static c => c.WrappedScalars);
        var encodedBlobs = report.Collections.Sum(static c => c.EncodedBlobs);
        var droppedIdFields = report.Collections.Sum(static c => c.DroppedIdFields);
        if (skippedNulls > 0 || wrappedScalars > 0 || encodedBlobs > 0 || droppedIdFields > 0)
        {
            Console.WriteLine();
            if (skippedNulls > 0)
            {
                Console.WriteLine($"Skipped null entries: {skippedNulls}");
            }
            if (wrappedScalars > 0)
            {
                Console.WriteLine($"Wrapped scalar/array entries as {{\"value\": ...}}: {wrappedScalars}");
            }
            if (encodedBlobs > 0)
            {
                Console.WriteLine($"Base64-encoded binary fields: {encodedBlobs}");
            }
            if (droppedIdFields > 0)
            {
                Console.WriteLine($"Dropped reserved 'id' fields (not used as document ID): {droppedIdFields}");
            }
        }

        return 0;
    }

    private static int WriteError(MigrationError error, bool json) =>
        Program.Error(error.Message, json, error.Code, error.RequestId, error.ExitCode);

    private static bool HasJsonFlag(string[] args)
    {
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] == "--json")
            {
                return true;
            }
        }
        return false;
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes} B");
        }
        if (bytes < 1024 * 1024)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:0.0} KiB");
        }
        return string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0):0.00} MiB");
    }
}
