using System.Collections.Frozen;
using Microsoft.AspNetCore.Routing;
using TerraScale.Server.Features.Projects.Members;

namespace TerraScale.Server;

public readonly record struct ProjectAccessRule(string Method, string Route, ProjectRole MinimumRole, ApiKeyScopes KeyScope)
{
    public bool SessionOnly => KeyScope == ApiKeyScopes.None;
}

public static class ProjectAccessPolicy
{
    public const string ProjectPrefix = "/projects/{projectId}";

    private const string Get = "GET";
    private const string Head = "HEAD";
    private const string Post = "POST";
    private const string Put = "PUT";
    private const string Patch = "PATCH";
    private const string Delete = "DELETE";
    private const string Database = "/databases/{database}";
    private const string Collection = Database + "/collections/{collection}";
    private const string Backups = Database + "/backups";
    private const string Webhook = "/webhooks/{webhookId}";
    private const string Bucket = "/buckets/{bucket}";

    private const ProjectRole Viewer = ProjectRole.Viewer;
    private const ProjectRole Member = ProjectRole.Member;
    private const ProjectRole Admin = ProjectRole.Admin;
    private const ProjectRole Owner = ProjectRole.Owner;
    private const ApiKeyScopes SessionOnly = ApiKeyScopes.None;
    private const ApiKeyScopes ReadKey = ApiKeyScopes.Read;
    private const ApiKeyScopes WriteKey = ApiKeyScopes.Write;
    private const ApiKeyScopes AdminKey = ApiKeyScopes.Admin;

    private static readonly ProjectAccessRule Unlisted = new(string.Empty, string.Empty, Owner, ApiKeyScopes.All);

    public static IReadOnlyList<ProjectAccessRule> Table { get; } =
    [
        new(Get, "", Viewer, ReadKey),
        new(Patch, "", Owner, SessionOnly),
        new(Delete, "", Owner, SessionOnly),
        new(Get, "/audit", Admin, AdminKey),
        new(Get, "/analytics", Viewer, ReadKey),
        new(Get, "/metrics/summary", Viewer, ReadKey),
        new(Get, "/usage", Viewer, ReadKey),
        new(Get, "/events", Viewer, ReadKey),
        new(Get, "/keys", Admin, SessionOnly),
        new(Post, "/keys", Admin, SessionOnly),
        new(Delete, "/keys/{keyId}", Admin, SessionOnly),
        new(Post, "/keys/{keyId}/rotate", Admin, SessionOnly),
        new(Get, "/oauth/clients", Admin, SessionOnly),
        new(Post, "/oauth/clients", Admin, SessionOnly),
        new(Patch, "/oauth/clients/{clientId}", Admin, SessionOnly),
        new(Delete, "/oauth/clients/{clientId}", Admin, SessionOnly),
        new(Post, "/oauth/clients/{clientId}/rotate-secret", Admin, SessionOnly),
        new(Get, "/members", Viewer, SessionOnly),
        new(Post, "/members/invite", Admin, SessionOnly),
        new(Patch, "/members/{userId}", Admin, SessionOnly),
        new(Delete, "/members/{userId}", Viewer, SessionOnly),
        new(Get, "/members/{userId}/removal-preview", Viewer, SessionOnly),
        new(Delete, "/invites/{inviteId}", Admin, SessionOnly),
        new(Get, "/databases", Viewer, ReadKey),
        new(Post, "/databases", Member, AdminKey),
        new(Get, Database, Viewer, ReadKey),
        new(Delete, Database, Admin, AdminKey),
        new(Post, Database + "/transactions", Member, WriteKey),
        new(Post, Database + "/live", Viewer, ReadKey),
        new(Get, Database + "/live", Viewer, ReadKey),
        new(Get, Database + "/events", Viewer, ReadKey),
        new(Get, Database + "/storage", Viewer, ReadKey),
        new(Post, Database + "/evict", Member, AdminKey),
        new(Post, Database + "/hydrate", Member, AdminKey),
        new(Get, Backups, Admin, AdminKey),
        new(Post, Backups, Admin, AdminKey),
        new(Delete, Backups + "/{backupId}", Admin, AdminKey),
        new(Get, Backups + "/{backupId}/download", Admin, AdminKey),
        new(Post, Backups + "/{backupId}/restore", Admin, AdminKey),
        new(Get, Database + "/collections", Viewer, ReadKey),
        new(Post, Database + "/collections", Member, AdminKey),
        new(Get, Collection, Viewer, ReadKey),
        new(Delete, Collection, Member, AdminKey),
        new(Post, Collection + "/fields", Member, AdminKey),
        new(Delete, Collection + "/fields/{field}", Member, AdminKey),
        new(Post, Collection + "/relations", Member, AdminKey),
        new(Delete, Collection + "/relations/{relation}", Member, AdminKey),
        new(Get, Collection + "/indexes", Viewer, ReadKey),
        new(Post, Collection + "/indexes", Member, AdminKey),
        new(Delete, Collection + "/indexes/{index}", Member, AdminKey),
        new(Get, Collection + "/documents", Viewer, ReadKey),
        new(Post, Collection + "/documents", Member, WriteKey),
        new(Get, Collection + "/documents/{id}", Viewer, ReadKey),
        new(Put, Collection + "/documents/{id}", Member, WriteKey),
        new(Patch, Collection + "/documents/{id}", Member, WriteKey),
        new(Delete, Collection + "/documents/{id}", Member, WriteKey),
        new(Post, Collection + "/query", Viewer, ReadKey),
        new(Post, Collection + "/search", Viewer, ReadKey),
        new(Get, Collection + "/search", Viewer, ReadKey),
        new(Post, Collection + "/aggregate", Viewer, ReadKey),
        new(Get, Collection + "/count", Viewer, ReadKey),
        new(Get, Collection + "/export", Viewer, ReadKey),
        new(Get, Collection + "/live", Viewer, ReadKey),
        new(Get, Collection + "/events", Viewer, ReadKey),
        new(Post, Collection + "/bulk/insert", Member, WriteKey),
        new(Post, Collection + "/bulk/update", Member, WriteKey),
        new(Post, Collection + "/bulk/delete", Member, WriteKey),
        new(Get, "/buckets", Viewer, ReadKey),
        new(Post, "/buckets", Member, AdminKey),
        new(Delete, Bucket, Member, AdminKey),
        new(Get, Bucket + "/objects", Viewer, ReadKey),
        new(Get, Bucket + "/objects/{*key}", Viewer, ReadKey),
        new(Head, Bucket + "/objects/{*key}", Viewer, ReadKey),
        new(Put, Bucket + "/objects/{*key}", Member, WriteKey),
        new(Delete, Bucket + "/objects/{*key}", Member, WriteKey),
        new(Get, "/webhooks", Admin, AdminKey),
        new(Post, "/webhooks", Admin, AdminKey),
        new(Get, Webhook, Admin, AdminKey),
        new(Patch, Webhook, Admin, AdminKey),
        new(Delete, Webhook, Admin, AdminKey),
        new(Get, Webhook + "/deliveries", Admin, AdminKey),
        new(Post, Webhook + "/deliveries/{deliveryId}/redeliver", Admin, AdminKey),
        new(Post, Webhook + "/rotate-secret", Admin, AdminKey),
        new(Post, Webhook + "/test", Admin, AdminKey),
    ];

    private static readonly FrozenDictionary<string, ProjectAccessRule> Rules =
        Table.ToFrozenDictionary(static rule => Key(rule.Method, rule.Route), StringComparer.Ordinal);

    public static ProjectAccessRule For(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.GetEndpoint() is RouteEndpoint { RoutePattern.RawText: { } route }
            && Relative(route) is { } relative
            && Rules.TryGetValue(Key(context.Request.Method, relative), out var rule)
                ? rule
                : Unlisted;
    }

    public static bool IsListed(string method, string route) =>
        Relative(route) is { } relative && Rules.ContainsKey(Key(method, relative));

    public static string? Relative(string route)
    {
        ArgumentNullException.ThrowIfNull(route);
        if (string.Equals(route, ProjectPrefix, StringComparison.Ordinal))
        {
            return string.Empty;
        }

        if (route.StartsWith(ProjectPrefix + "/", StringComparison.Ordinal))
        {
            return route[ProjectPrefix.Length..];
        }

        var first = route.AsSpan().TrimStart('/');
        var end = first.IndexOf('/');
        return ApiKeyScopePolicy.IsProjectInferredRoot(end < 0 ? first : first[..end]) ? route : null;
    }

    private static string Key(string method, string route) => method.ToUpperInvariant() + " " + route;
}
