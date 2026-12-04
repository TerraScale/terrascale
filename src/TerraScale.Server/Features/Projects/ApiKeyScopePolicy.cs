namespace TerraScale.Server;

public readonly record struct ApiKeyScopesParsed(ApiKeyScopes Scopes);

public readonly record struct ApiKeyScopesInvalid(string Message);

public readonly union ApiKeyScopesParseOutcome(ApiKeyScopesParsed, ApiKeyScopesInvalid);

public static class ApiKeyScopePolicy
{
    public const string ReadScope = "read";
    public const string WriteScope = "write";
    public const string AdminScope = "admin";

    private const int MaxRequestedScopes = 16;

    private static readonly string[] ReadOnlyCollectionActions = ["query", "search", "aggregate", "events"];

    public static ApiKeyScopesParseOutcome Parse(IReadOnlyList<string>? requested)
    {
        if (requested is null)
        {
            return new ApiKeyScopesParsed(ApiKeyScopes.All);
        }

        if (requested.Count is 0 or > MaxRequestedScopes)
        {
            return new ApiKeyScopesInvalid($"scopes must list between 1 and {MaxRequestedScopes} values from read, write, admin.");
        }

        var scopes = ApiKeyScopes.None;
        for (var i = 0; i < requested.Count; i++)
        {
            var scope = FromName(requested[i]);
            if (scope == ApiKeyScopes.None)
            {
                return new ApiKeyScopesInvalid("scopes may only contain read, write or admin.");
            }

            scopes |= scope;
        }

        return new ApiKeyScopesParsed(scopes);
    }

    public static ApiKeyScopes FromStored(string? stored)
    {
        if (stored is null)
        {
            return ApiKeyScopes.All;
        }

        var scopes = ApiKeyScopes.None;
        foreach (var part in stored.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            scopes |= FromName(part);
        }

        return scopes;
    }

    public static string ToStored(ApiKeyScopes scopes) => string.Join(',', ToNames(scopes));

    public static IReadOnlyList<string> ToNames(ApiKeyScopes scopes)
    {
        var names = new List<string>(3);
        if (scopes.HasFlag(ApiKeyScopes.Read))
        {
            names.Add(ReadScope);
        }

        if (scopes.HasFlag(ApiKeyScopes.Write))
        {
            names.Add(WriteScope);
        }

        if (scopes.HasFlag(ApiKeyScopes.Admin))
        {
            names.Add(AdminScope);
        }

        return names;
    }

    public static string Describe(ApiKeyScopes scope) => string.Join(" + ", ToNames(scope));

    public static ApiKeyScopes Required(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var method = request.Method;
        var segments = (request.Path.Value ?? string.Empty).Split('/', StringSplitOptions.RemoveEmptyEntries);
        var section = segments.Length > 2 && string.Equals(segments[0], "projects", StringComparison.OrdinalIgnoreCase)
            ? segments[2].ToLowerInvariant()
            : string.Empty;

        if (section is "webhooks" or "keys" or "oauth" || IsBackupRoute(segments))
        {
            return ApiKeyScopes.Admin;
        }

        if (HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method))
        {
            return ApiKeyScopes.Read;
        }

        return section switch
        {
            "databases" => DatabaseWriteScope(segments),
            "buckets" => BucketWriteScope(segments),
            _ => ApiKeyScopes.Admin,
        };
    }

    private static ApiKeyScopes DatabaseWriteScope(string[] segments)
    {
        if (segments.Length == 5 && string.Equals(segments[4], "transactions", StringComparison.OrdinalIgnoreCase))
        {
            return ApiKeyScopes.Write;
        }

        if (segments.Length < 7 || !string.Equals(segments[4], "collections", StringComparison.OrdinalIgnoreCase))
        {
            return ApiKeyScopes.Admin;
        }

        var action = segments[6];
        if (segments.Length == 7 && ReadOnlyCollectionActions.Contains(action, StringComparer.OrdinalIgnoreCase))
        {
            return ApiKeyScopes.Read;
        }

        return string.Equals(action, "documents", StringComparison.OrdinalIgnoreCase) && segments.Length <= 8
            ? ApiKeyScopes.Write
            : ApiKeyScopes.Admin;
    }

    private static ApiKeyScopes BucketWriteScope(string[] segments) =>
        segments.Length >= 6 && string.Equals(segments[4], "objects", StringComparison.OrdinalIgnoreCase)
            ? ApiKeyScopes.Write
            : ApiKeyScopes.Admin;

    private static bool IsBackupRoute(string[] segments) =>
        segments.Length >= 5
        && string.Equals(segments[2], "databases", StringComparison.OrdinalIgnoreCase)
        && string.Equals(segments[4], "backups", StringComparison.OrdinalIgnoreCase);

    private static ApiKeyScopes FromName(string? name) => name?.Trim().ToLowerInvariant() switch
    {
        ReadScope => ApiKeyScopes.Read,
        WriteScope => ApiKeyScopes.Write,
        AdminScope => ApiKeyScopes.Admin,
        _ => ApiKeyScopes.None,
    };
}
