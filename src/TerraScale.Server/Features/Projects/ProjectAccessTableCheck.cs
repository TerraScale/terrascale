using Microsoft.AspNetCore.Routing;

namespace TerraScale.Server.Features.Projects;

public static class ProjectAccessTableCheck
{
    extension(WebApplication app)
    {
        public WebApplication RequireProjectAccessRows()
        {
            var mapped = new HashSet<string>(StringComparer.Ordinal);
            var unlisted = new List<string>();
            foreach (var endpoint in ((IEndpointRouteBuilder)app).DataSources.SelectMany(static source => source.Endpoints).OfType<RouteEndpoint>())
            {
                if (endpoint.RoutePattern.RawText is not { } route || ProjectAccessPolicy.Relative(route) is not { } relative)
                {
                    continue;
                }

                foreach (var method in endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? [])
                {
                    mapped.Add(method + " " + relative);
                    if (!ProjectAccessPolicy.IsListed(method, route))
                    {
                        unlisted.Add(method + " " + route);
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
                    $"Every project route needs exactly one row in ProjectAccessPolicy.Table; unlisted: [{string.Join(", ", unlisted)}]; stale: [{string.Join(", ", stale)}]");
        }
    }
}
