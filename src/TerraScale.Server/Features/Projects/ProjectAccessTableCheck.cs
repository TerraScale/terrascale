using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;

namespace TerraScale.Server.Features.Projects;

public static class ProjectAccessTableCheck
{
    private const string ProjectsSegment = "projects";

    private static readonly string[] EveryMethod = ["GET", "HEAD", "POST", "PUT", "PATCH", "DELETE", "OPTIONS"];

    extension(WebApplication app)
    {
        public WebApplication RequireProjectAccessRows()
        {
            var mapped = new HashSet<string>(StringComparer.Ordinal);
            var unlisted = new List<string>();
            var unplaceable = new List<string>();
            foreach (var endpoint in ((IEndpointRouteBuilder)app).DataSources.SelectMany(static source => source.Endpoints).OfType<RouteEndpoint>())
            {
                if (endpoint.RoutePattern.RawText is not { } route || !IsProjectScoped(endpoint.RoutePattern, route))
                {
                    continue;
                }

                var name = endpoint.DisplayName ?? "unnamed endpoint";
                if (ProjectAccessPolicy.Relative(route) is not { } relative)
                {
                    unplaceable.Add($"{route} ({name})");
                    continue;
                }

                var declared = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods is { Count: > 0 } methods ? methods : EveryMethod;
                foreach (var method in declared)
                {
                    mapped.Add(method.ToUpperInvariant() + " " + relative);
                    if (!ProjectAccessPolicy.IsListed(method, route))
                    {
                        unlisted.Add($"{method} {route} ({name})");
                    }
                }
            }

            var stale = ProjectAccessPolicy.Table
                .Select(static rule => rule.Method + " " + rule.Route)
                .Where(row => !mapped.Contains(row))
                .ToArray();
            return unlisted.Count == 0 && unplaceable.Count == 0 && stale.Length == 0
                ? app
                : throw new InvalidOperationException(
                    $"Every project route needs exactly one row in ProjectAccessPolicy.Table. Add a row for each of these methods and routes: [{string.Join(", ", unlisted)}]. A row cannot cover these routes until they are written as /projects/{{projectId}}/... with no route constraint: [{string.Join(", ", unplaceable)}]. Remove these rows, which match no route: [{string.Join(", ", stale)}].");
        }
    }

    private static bool IsProjectScoped(RoutePattern pattern, string route) =>
        ProjectAccessPolicy.Relative(route) is not null || UnderProjects(pattern);

    private static bool UnderProjects(RoutePattern pattern) =>
        pattern.PathSegments.Count >= 2
        && pattern.PathSegments[0].Parts is [RoutePatternLiteralPart { Content: var literal }]
        && literal.Equals(ProjectsSegment, StringComparison.OrdinalIgnoreCase)
        && pattern.PathSegments[1].Parts.Any(static part => part.IsParameter);
}
