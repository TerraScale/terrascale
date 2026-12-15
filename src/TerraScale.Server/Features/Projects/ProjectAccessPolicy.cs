using System.Collections.Frozen;
using System.Runtime.CompilerServices;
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
    private const string QueueRoute = Database + "/queues/{queue}";
    private const string Backups = Database + "/backups";
    private const string Webhook = "/webhooks/{webhookId}";
    private const string Bucket = "/buckets/{bucket}";
    private const string App = "/apps/{app}";
    private const string Container = "/containers/{service}";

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
        new(Get, "/containers/usage", Owner, SessionOnly),
        new(Get, "/events", Viewer, ReadKey),
        new(Get, "/auth/features", Admin, SessionOnly),
        new(Get, "/auth/features/{key}", Viewer, ReadKey),
        new(Put, "/auth/features/{key}", Admin, SessionOnly),
        new(Delete, "/auth/features/{key}", Admin, SessionOnly),
        new(Get, "/auth/page", Viewer, ReadKey),
        new(Put, "/auth/page", Admin, SessionOnly),
        new(Delete, "/auth/page", Admin, SessionOnly),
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
        new(Get, "/apps", Viewer, ReadKey),
        new(Get, App + "/users/{userId}/tenant", Admin, AdminKey),
        new(Get, App + "/users/{userId}/database", Admin, AdminKey),
        new(Get, App, Viewer, ReadKey),
        new(Post, App + "/deploy", Admin, AdminKey),
        new(Post, App + "/invoke", Admin, AdminKey),
        new(Get, App + "/logs", Admin, AdminKey),
        new(Post, App + "/rollback", Admin, AdminKey),
        new(Delete, App, Admin, AdminKey),
        new(Get, "/app-domains", Owner, SessionOnly),
        new(Post, "/app-domains", Owner, SessionOnly),
        new(Post, "/app-domains/{id}/verify", Owner, SessionOnly),
        new(Delete, "/app-domains/{id}", Owner, SessionOnly),
        new(Get, "/containers", Owner, SessionOnly),
        new(Get, Container, Owner, SessionOnly),
        new(Post, Container + "/deploy", Owner, SessionOnly),
        new(Post, Container + "/rollback", Owner, SessionOnly),
        new(Get, "/dashboard/database-capacity", Viewer, SessionOnly),
        new(Get, "/dashboard/views", Viewer, SessionOnly),
        new(Post, "/dashboard/views", Admin, SessionOnly),
        new(Put, "/dashboard/views/{viewId}", Admin, SessionOnly),
        new(Delete, "/dashboard/views/{viewId}", Admin, SessionOnly),
        new(Put, "/dashboard/default-view", Admin, SessionOnly),
        new(Delete, "/dashboard/default-view", Admin, SessionOnly),
        new(Get, "/dashboard/preferences", Viewer, SessionOnly),
        new(Put, "/dashboard/preferences/pins/{database}", Viewer, SessionOnly),
        new(Delete, "/dashboard/preferences/pins/{database}", Viewer, SessionOnly),
        new(Post, "/dashboard/preferences/recents", Viewer, SessionOnly),
        new(Delete, "/dashboard/preferences/recents", Viewer, SessionOnly),
        new(Put, "/dashboard/preferences/filter", Viewer, SessionOnly),
        new(Delete, "/dashboard/preferences/filter", Viewer, SessionOnly),
        new(Get, "/tenancy", Admin, AdminKey),
        new(Put, "/tenancy", Admin, AdminKey),
        new(Get, "/tenancy/issues", Admin, AdminKey),
        new(Post, "/tenancy/issues/{issueId}/retry", Admin, AdminKey),
        new(Post, "/database-directory/resolve", Admin, AdminKey),
        new(Get, "/schema-rollout-jobs", Admin, AdminKey),
        new(Post, "/schema-rollout-jobs", Admin, AdminKey),
        new(Post, "/schema-rollout-jobs/{id}/{action}", Admin, AdminKey),
        new(Get, "/tenants", Admin, AdminKey),
        new(Post, "/tenants", Admin, AdminKey),
        new(Get, "/tenants/{tenantId}", Admin, AdminKey),
        new(Post, "/tenants/{tenantId}/databases", Admin, AdminKey),
        new(Get, "/database-directory", Viewer, ReadKey),
        new(Get, "/schema-templates", Admin, AdminKey),
        new(Get, "/schema-templates/{template}/{version}", Admin, AdminKey),
        new(Post, "/schema-templates", Admin, AdminKey),
        new(Post, "/schema-rollouts", Admin, AdminKey),
        new(Get, "/databases", Viewer, ReadKey),
        new(Post, "/databases", Member, AdminKey),
        new(Get, Database, Viewer, ReadKey),
        new(Delete, Database, Admin, AdminKey),
        new(Get, Database + "/queues", Viewer, ReadKey),
        new(Post, QueueRoute + "/configure", Admin, AdminKey),
        new(Post, QueueRoute + "/send", Member, WriteKey),
        new(Post, QueueRoute + "/batch", Member, WriteKey),
        new(Post, QueueRoute + "/receive", Member, ReadKey | WriteKey),
        new(Post, QueueRoute + "/ack", Member, WriteKey),
        new(Post, QueueRoute + "/retry", Member, WriteKey),
        new(Post, QueueRoute + "/extend", Member, WriteKey),
        new(Get, QueueRoute + "/dead", Viewer, ReadKey),
        new(Post, QueueRoute + "/replay", Admin, AdminKey),
        new(Get, Database + "/channels", Viewer, ReadKey),
        new(Get, Database + "/channels/socket", Member, ReadKey | WriteKey),
        new(Post, Database + "/channels/{channel}/broadcast", Member, WriteKey),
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
        new(Post, Collection + "/vector-search", Viewer, ReadKey),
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

    private static readonly FrozenDictionary<string, FrozenDictionary<string, ProjectAccessRule>> RulesByRoute =
        Table.GroupBy(static rule => rule.Route, StringComparer.Ordinal)
            .ToFrozenDictionary(
                static group => group.Key,
                static group => group.ToFrozenDictionary(static rule => rule.Method, StringComparer.OrdinalIgnoreCase),
                StringComparer.Ordinal);

    private static readonly ConditionalWeakTable<Endpoint, EndpointRuleEntry> EndpointRules = [];

    private static readonly EndpointRuleEntry UnlistedEntry = new(null, Unlisted, null);

    public static ProjectAccessRule For(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.GetEndpoint() is not { } endpoint)
        {
            return Unlisted;
        }

        var entry = EndpointRules.GetValue(endpoint, CreateEntry);
        return entry.Resolve(context.Request.Method);
    }

    private static EndpointRuleEntry CreateEntry(Endpoint endpoint)
    {
        if (endpoint is not RouteEndpoint { RoutePattern.RawText: { } route }
            || Relative(route) is not { } relative
            || !RulesByRoute.TryGetValue(relative, out var byMethod))
        {
            return UnlistedEntry;
        }

        var methods = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods;
        if (methods is [var onlyMethod] && byMethod.TryGetValue(onlyMethod, out var onlyRule))
        {
            return new EndpointRuleEntry(onlyRule.Method, onlyRule, byMethod);
        }

        if (byMethod.Count == 1)
        {
            foreach (var pair in byMethod)
            {
                return new EndpointRuleEntry(pair.Value.Method, pair.Value, byMethod);
            }
        }

        return new EndpointRuleEntry(null, Unlisted, byMethod);
    }

    private sealed class EndpointRuleEntry(
        string? singleMethod,
        ProjectAccessRule singleRule,
        FrozenDictionary<string, ProjectAccessRule>? byMethod)
    {
        public ProjectAccessRule Resolve(string method)
        {
            if (singleMethod is not null && string.Equals(method, singleMethod, StringComparison.Ordinal))
            {
                return singleRule;
            }

            return byMethod is not null && byMethod.TryGetValue(method, out var rule)
                ? rule
                : Unlisted;
        }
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
