using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;

namespace TerraScale.Server.Features.Projects;

public static class ProjectAccessTableCheck
{
    private const string InternalPrefix = "/internal/";
    private const string ProjectsSegment = "projects";

    private static readonly string[] EveryMethod = ["GET", "HEAD", "POST", "PUT", "PATCH", "DELETE", "OPTIONS"];

    extension(WebApplication app)
    {
        public WebApplication RequireProjectAccessRows()
        {
            var mapped = new HashSet<string>(StringComparer.Ordinal);
            var unlisted = new List<string>();
            foreach (var endpoint in ((IEndpointRouteBuilder)app).DataSources.SelectMany(static source => source.Endpoints).OfType<RouteEndpoint>())
            {
                if (endpoint.RoutePattern.RawText is not { } route || !IsProjectScoped(endpoint.RoutePattern, route))
                {
                    continue;
                }

                var declared = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods is { Count: > 0 } methods ? methods : EveryMethod;
                foreach (var method in declared)
                {
                    if (ProjectAccessPolicy.Relative(route) is { } relative)
                    {
                        mapped.Add(method.ToUpperInvariant() + " " + relative);
                    }

                    if (!ProjectAccessPolicy.IsListed(method, route))
                    {
                        unlisted.Add($"{method} {route} ({endpoint.DisplayName ?? "unnamed endpoint"})");
                    }
                }
            }

            var stale = ProjectAccessPolicy.Table
                .Select(static rule => rule.Method + " " + rule.Route)
                .Where(row => !mapped.Contains(row))
                .ToArray();
            return unlisted.Count == 0 && stale.Length == 0
                ? app
                : throw new InvalidOperationException(
                    $"Every project route needs exactly one row in ProjectAccessPolicy.Table, written as /projects/{{projectId}}/... with no route constraint and with its HTTP methods declared; unlisted: [{string.Join(", ", unlisted)}]; stale: [{string.Join(", ", stale)}]");
        }
    }

    private static bool IsProjectScoped(RoutePattern pattern, string route) =>
        ProjectAccessPolicy.Relative(route) is not null
        || (!route.StartsWith(InternalPrefix, StringComparison.OrdinalIgnoreCase)
            && (pattern.Parameters.Any(static parameter => IsProjectIdName(parameter.Name)) || HasParameterAfterProjects(pattern)));

    private static bool IsProjectIdName(string name)
    {
        var normalized = name.Replace("_", string.Empty, StringComparison.Ordinal).Replace("-", string.Empty, StringComparison.Ordinal);
        return normalized.Equals("projectid", StringComparison.OrdinalIgnoreCase) || normalized.Equals("project", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasParameterAfterProjects(RoutePattern pattern)
    {
        for (var index = 0; index + 1 < pattern.PathSegments.Count; index++)
        {
            if (pattern.PathSegments[index].Parts is [RoutePatternLiteralPart { Content: var literal }]
                && literal.Equals(ProjectsSegment, StringComparison.OrdinalIgnoreCase)
                && pattern.PathSegments[index + 1].Parts.Any(static part => part.IsParameter))
            {
                return true;
            }
        }

        return false;
    }
}
