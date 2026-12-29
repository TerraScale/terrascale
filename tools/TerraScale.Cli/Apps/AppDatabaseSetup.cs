using TerraScale;

namespace TerraScale.Cli.Apps;

internal static class AppDatabaseSetup
{
    internal static async Task<int> EnsureAsync(TerraScaleClient client, string projectId, LoadedAppProject project,
        bool create, bool json, bool local, CancellationToken ct)
    {
        int Failure(ApiFailure failure, string action) => failure is Forbidden or Unauthorized
            ? AppCliOutput.WriteError($"The API key cannot {action} in project '{projectId}'. Use a key with permission to {action}.",
                json, failure.Code, failure.RequestId, AppExitCodes.Auth)
            : AppCliOutput.WriteApiFailure(failure, action, json);

        var databases = new List<string>();
        var collections = new List<(string Database, string Name)>();
        var bindings = project.Manifest.Databases
            .Where(pair => (!local || pair.Key == "main") && !pair.Value.Tenant && pair.Value.Name is not null)
            .GroupBy(pair => pair.Value.Name!, StringComparer.Ordinal);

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

        if (databases.Count == 0 && collections.Count == 0)
        {
            return AppExitCodes.Ok;
        }

        var missing = string.Join(", ", databases.Select(db => $"database '{db}'")
            .Concat(collections.Select(col => $"collection '{col.Database}/{col.Name}'")));
        var message = $"Missing in project '{projectId}': {missing}.";
        if (!json)
        {
            Console.Error.WriteLine(message);
        }
        if (!create && !json && !Console.IsInputRedirected && !Console.IsErrorRedirected)
        {
            Console.Error.Write("Create these resources before deploying? [y/N] ");
            var answer = (await Console.In.ReadLineAsync(ct).ConfigureAwait(false))?.Trim();
            create = string.Equals(answer, "y", StringComparison.OrdinalIgnoreCase)
                || string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase);
        }
        if (!create)
        {
            return AppCliOutput.WriteError((json ? message + " " : "") +
                "Create the missing resources or run ts app deploy --create-databases.", json, "missing_databases", exitCode: AppExitCodes.NotFound);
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
        return AppExitCodes.Ok;
    }
}
