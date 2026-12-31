using TerraScale;

namespace TerraScale.Cli.Apps;

internal static class AppDatabaseSetup
{
    internal static async ValueTask<AppDeployFailure?> CheckGitHubAsync(AppsClient apps, string projectId, string appName,
        System.Text.Json.JsonElement manifest, AppDevConfig config, CancellationToken ct)
    {
        var request = new AppRequirementsRequest(manifest, config.Collections, config.Secrets);
        return await apps.CheckRequirementsAsync(projectId, appName, request, ct) switch
        {
            ApiFailure error => new AppDeployFailure(error.Message, error.Code, AppCliOutput.ExitCodeFor(error), error.RequestId),
            MissingAppResources { Databases.Count: 0, Collections.Count: 0, Secrets.Count: 0 } => null,
            MissingAppResources missing => new AppDeployFailure("Create the missing resources before deploying. " +
                string.Join(", ", missing.Databases.Select(x => $"Database {x}").Concat(missing.Collections.Select(x => $"Collection {x}"))
                    .Concat(missing.Secrets.Select(x => $"Secret {x}"))), "missing_resources", AppExitCodes.NotFound),
        };
    }

    private static string ShellValue(string value) => value.Replace("'", "'\\''", StringComparison.Ordinal);

    internal static async Task<int> EnsureAsync(TerraScaleClient client, string projectId, LoadedAppProject project,
        bool create, bool json, bool local, CancellationToken ct)
    {
        var failure = await CheckAsync(client, projectId, project, project.Manifest.Name, create, json, local, null, ct);
        return failure is null ? AppExitCodes.Ok
            : AppCliOutput.WriteError(failure.Message, json, failure.Code, failure.RequestId, failure.ExitCode);
    }

    internal static async Task<AppDeployFailure?> CheckAsync(TerraScaleClient client, string projectId, LoadedAppProject project,
        string appName, bool create, bool json, bool local, IReadOnlyDictionary<string, string>? overrides, CancellationToken ct,
        IReadOnlyDictionary<string, string>? bucketOverrides = null)
    {
        AppDeployFailure Failure(ApiFailure failure, string action) => failure is Forbidden or Unauthorized
            ? new AppDeployFailure($"The API key cannot {action} in project '{projectId}'. Use a key with permission to {action}.",
                failure.Code, AppExitCodes.Auth, failure.RequestId)
            : new AppDeployFailure(failure.Message, failure.Code, AppCliOutput.ExitCodeFor(failure), failure.RequestId);

        var databases = new List<string>();
        var collections = new List<(string Database, string Name)>();
        var bindings = project.Manifest.Databases
            .Where(pair => (!local || pair.Key == "main") && !pair.Value.Tenant && pair.Value.Name is not null)
            .GroupBy(pair => overrides?.GetValueOrDefault(pair.Key) ?? pair.Value.Name!, StringComparer.Ordinal);

        foreach (var group in bindings)
        {
            var database = group.Key;
            var details = await client.Projects.GetDatabaseAsync(projectId, database, ct).ConfigureAwait(false);
            if (details is ApiFailure dbFailure)
            {
                if (dbFailure is not NotFound)
                {
                    return Failure(dbFailure, $"inspect database '{database}'");
                }
                databases.Add(database);
            }

            if (!group.Any(pair => pair.Key == "main"))
            {
                continue;
            }

            foreach (var name in project.DevConfig.Collections.Distinct(StringComparer.Ordinal))
            {
                if (details is DatabaseDetails)
                {
                    var result = await client.Database(projectId, database).GetCollectionAsync(name, ct).ConfigureAwait(false);
                    if (result is CollectionDefinition)
                    {
                        continue;
                    }
                    if (result is ApiFailure error && error is not NotFound)
                    {
                        return Failure(error, $"inspect collection '{database}/{name}'");
                    }
                }
                collections.Add((database, name));
            }
        }

        var secrets = new List<string>();
        if (!local && overrides is null && project.DevConfig.Secrets.Count > 0)
        {
            var result = await client.Apps.ListSecretsAsync(projectId, appName, ct);
            if (result is ApiFailure error && error is not NotFound)
            {
                return Failure(error, "list app secrets");
            }
            var existing = result switch
            {
                AppSecretListResponse list => list.Items.Select(item => item.Name),
                ApiFailure => [],
            };
            secrets.AddRange(project.DevConfig.Secrets.Except(existing, StringComparer.Ordinal));
        }
        if (databases.Count + collections.Count + secrets.Count == 0)
        {
            return null;
        }

        var missing = string.Join(", ", databases.Select(db => $"database '{db}'")
            .Concat(collections.Select(col => $"collection '{col.Database}/{col.Name}'"))
            .Concat(secrets.Select(name => $"secret '{name}'")));
        var message = $"Missing in project '{projectId}': {missing}.";
        var interactive = Program.Interactive(json);
        if (interactive && (!create || secrets.Count > 0))
        {
            Console.Error.WriteLine(message);
            Console.Error.Write("Create them now? [Y/n] ");
            create = await Console.In.ReadLineAsync(ct) is { } answer && answer.Trim().ToLowerInvariant() is "" or "y" or "yes";
        }
        if (!create || (!interactive && secrets.Count > 0))
        {
            var commands = secrets.Select(name => $"ts secrets set {name} --name {appName} --stdin").ToList();
            if (databases.Count + collections.Count > 0)
            {
                if (overrides is null)
                {
                    commands.Add($"ts deploy --name {appName} --create-databases");
                }
                else
                {
                    var bindingsForPreview = string.Concat(overrides.Select(pair => $" --db '{ShellValue(pair.Key)}={ShellValue(pair.Value)}'"));
                    var buckets = bucketOverrides is null ? "" : string.Concat(bucketOverrides.Select(pair => $" --bucket '{ShellValue(pair.Key)}={ShellValue(pair.Value)}'"));
                    commands.Add($"Run in a terminal to create preview resources: ts preview --name {appName}{bindingsForPreview}{buckets}");
                }
            }
            return new AppDeployFailure(message + $"\nRun in {project.Directory}:\n" + string.Join("\n", commands), "missing_resources", AppExitCodes.NotFound);
        }

        foreach (var name in secrets)
        {
            var input = await AppSecretInput.ReadAsync(name, "text", null, false, null, false, ct);
            if (input is TerraScale.Hosting.HostingError invalid)
            {
                return new AppDeployFailure(invalid.Message, invalid.Code, AppExitCodes.Usage);
            }
            if (input is AppSecretPayload payload && await client.Apps.SetSecretAsync(projectId, appName, name,
                new PutAppSecretRequest(payload.Kind, payload.Value, null), ct) is ApiFailure failure)
            {
                return Failure(failure, $"set secret '{name}'");
            }
        }
        foreach (var database in databases)
        {
            var result = await client.Projects.CreateDatabaseAsync(projectId, database, ct).ConfigureAwait(false);
            if (result is ApiFailure failure && failure is not Conflict)
            {
                return Failure(failure, $"create database '{database}'");
            }
        }
        foreach (var (database, name) in collections)
        {
            var result = await client.Database(projectId, database)
                .CreateCollectionAsync(name, CollectionMode.Schemaless, ct).ConfigureAwait(false);
            if (result is ApiFailure failure && failure is not Conflict)
            {
                return Failure(failure, $"create collection '{database}/{name}'");
            }
        }
        return null;
    }
}
