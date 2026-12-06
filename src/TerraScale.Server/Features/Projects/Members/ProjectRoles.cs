namespace TerraScale.Server.Features.Projects.Members;

public enum ProjectRole
{
    None = 0,
    Viewer = 1,
    Member = 2,
    Admin = 3,
    Owner = 4,
}

public static class ProjectRoles
{
    public const string Owner = "owner";
    public const string Admin = "admin";
    public const string Member = "member";
    public const string Viewer = "viewer";

    public const string AssignableDescription = "admin, member or viewer";

    private static readonly string[] Names = [string.Empty, Viewer, Member, Admin, Owner];

    public static IReadOnlyList<string> Assignable { get; } = [Admin, Member, Viewer];

    public static string Name(ProjectRole role) =>
        (int)role >= 0 && (int)role < Names.Length ? Names[(int)role] : string.Empty;

    public static ProjectRole Parse(string? name) => name?.Trim().ToLowerInvariant() switch
    {
        Owner => ProjectRole.Owner,
        Admin => ProjectRole.Admin,
        Member => ProjectRole.Member,
        Viewer => ProjectRole.Viewer,
        _ => ProjectRole.None,
    };

    public static ProjectRole ParseAssignable(string? name)
    {
        var role = Parse(name);
        return role is ProjectRole.Admin or ProjectRole.Member or ProjectRole.Viewer ? role : ProjectRole.None;
    }

    public static ProjectRole RequiredFor(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var segments = ApiKeyScopePolicy.ResourceSegments(request.Path.Value);
        var section = segments.Length > 0 ? segments[0].ToLowerInvariant() : string.Empty;
        if (section is "keys" or "oauth")
        {
            return ProjectRole.Admin;
        }

        if (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) || HttpMethods.IsOptions(request.Method))
        {
            return ProjectRole.Viewer;
        }

        if (section is "webhooks")
        {
            return ProjectRole.Admin;
        }

        if (section is "databases" && segments.Length == 2 && HttpMethods.IsDelete(request.Method))
        {
            return ProjectRole.Admin;
        }

        if (section is "databases" && segments.Length >= 3 && string.Equals(segments[2], "backups", StringComparison.OrdinalIgnoreCase))
        {
            return ProjectRole.Admin;
        }

        return ApiKeyScopePolicy.Required(request) == ApiKeyScopes.Read ? ProjectRole.Viewer : ProjectRole.Member;
    }

    public static string InsufficientMessage(ProjectRole actual, ProjectRole required) =>
        $"Your project role '{Name(actual)}' cannot perform this operation; it requires '{Name(required)}' or higher.";
}
