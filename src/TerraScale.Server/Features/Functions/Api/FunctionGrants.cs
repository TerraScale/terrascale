using TerraScale.Engine;

namespace TerraScale.Server.Features.Functions.Api;

public static class FunctionGrants
{
    public const int MaxGrants = 100;

    public static FunctionResult<IReadOnlyList<GrantRecord>> Check(FunctionCaller caller, IReadOnlyList<GrantRecord>? grants)
    {
        if (grants is null)
        {
            return FunctionProblem.Invalid("grants must be a list.");
        }

        if (grants.Count > MaxGrants)
        {
            return FunctionProblem.Invalid($"A function can hold at most {MaxGrants} grants.");
        }

        var seen = new HashSet<(string, string, string)>();
        var accepted = new List<GrantRecord>(grants.Count);
        foreach (var grant in grants)
        {
            if (grant is null)
            {
                return FunctionProblem.Invalid("A grant cannot be null.");
            }

            if (Invalid(grant) is { } message)
            {
                return FunctionProblem.Invalid(message);
            }

            if (Needed(grant) is var needed && caller.KeyScopes is { } scopes && (scopes & needed) != needed)
            {
                return new FunctionProblem(
                    StatusCodes.Status403Forbidden,
                    "grant_exceeds_caller",
                    $"This API key cannot grant {grant.Access} on the {grant.Kind} {grant.Name}, because it does not hold the {ApiKeyScopePolicy.Describe(needed)} scope itself.");
            }

            if (!caller.ReachesProjectDatabases && ReachesDatabase(grant))
            {
                return new FunctionProblem(
                    StatusCodes.Status403Forbidden,
                    "grant_exceeds_caller",
                    $"This API key cannot grant {grant.Access} on the {grant.Kind} {grant.Name}, because it is kept out of the project's databases.");
            }

            if (seen.Add((grant.Kind, grant.Name, grant.Access)))
            {
                accepted.Add(grant);
            }
        }

        return accepted;
    }

    public static bool MayMapDatabases(FunctionCaller caller)
    {
        const ApiKeyScopes both = ApiKeyScopes.DbRead | ApiKeyScopes.DbWrite;
        return caller.ReachesProjectDatabases && (caller.KeyScopes is not { } scopes || (scopes & both) == both);
    }

    public static FunctionProblem? ChoosingCode(FunctionCaller caller, FunctionRecord function) =>
        !caller.ReachesProjectDatabases && function.Grants.Any(ReachesDatabase)
            ? new FunctionProblem(
                StatusCodes.Status403Forbidden,
                "grant_exceeds_caller",
                $"This API key cannot choose which version of {function.Name} runs, because the function reaches the project's databases and the key is kept out of them.")
            : null;

    private static bool ReachesDatabase(GrantRecord grant) => grant.Kind is "database" or "queue";

    private static string? Invalid(GrantRecord grant) => grant.Kind switch
    {
        "database" or "queue" when grant.Access is not ("read" or "write") => $"A {grant.Kind} grant has access read or write.",
        "bucket" when grant.Access is not ("read" or "write") => "A bucket grant has access read or write.",
        "function" when grant.Access != "call" => "A function grant has access call.",
        "database" when !FunctionNames.IsDatabase(grant.Name) => $"The database name {grant.Name} is not valid.",
        "queue" when !ValidQueue(grant.Name) => $"A queue grant names database/collection; {grant.Name} is not valid.",
        "bucket" when !Identifiers.IsValidName(grant.Name) => $"The bucket name {grant.Name} is not valid.",
        "function" when !FunctionNames.IsFunction(grant.Name) => $"The function name {grant.Name} is not valid.",
        "database" or "queue" or "bucket" or "function" => null,
        _ => $"The grant kind {grant.Kind} is unknown; use database, bucket, queue or function.",
    };

    private static bool ValidQueue(string name) =>
        name.Split('/') is [var database, var collection] && FunctionNames.IsDatabase(database) && Identifiers.IsValidName(collection);

    private static ApiKeyScopes Needed(GrantRecord grant) => (grant.Kind, grant.Access) switch
    {
        ("database" or "queue", "read") => ApiKeyScopes.DbRead,
        ("database" or "queue", "write") => ApiKeyScopes.DbWrite,
        ("bucket", "read") => ApiKeyScopes.FilesRead,
        ("bucket", "write") => ApiKeyScopes.FilesWrite,
        ("function", "call") => ApiKeyScopes.FunctionsInvoke,
        _ => ApiKeyScopes.All,
    };
}
