using System.Collections.Frozen;

namespace TerraScale.Server.Features.Hosting;

internal static class AppPlatformHosts
{
    private static readonly string? Project =
        Environment.GetEnvironmentVariable("TS_APP_PLATFORM_PROJECT_ID")?.Trim();

    private static readonly FrozenSet<string> Hosts =
        (Environment.GetEnvironmentVariable("TS_APP_PLATFORM_HOSTS") ?? string.Empty)
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(static host => host.ToLowerInvariant())
        .ToFrozenSet(StringComparer.Ordinal);

    internal static void Validate(ServerConfig config)
    {
        if (Hosts.Count == 0)
        {
            return;
        }

        var platform = new Uri(config.PublicUrl).Host;
        var taken = config.Regions.Select(static region => new Uri(region.Url).Host).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!TerraScale.Hosting.AppOrigins.IsValidProjectId(Project)
            || Hosts.Any(host => taken.Contains(host) || !IsDirectChild(host, platform)))
        {
            throw new InvalidOperationException(
                "Set TS_APP_PLATFORM_PROJECT_ID to the owning project and list only unused names directly below the platform host in TS_APP_PLATFORM_HOSTS.");
        }
    }

    internal static bool Allows(string host, string projectId, string platformHost) =>
        Hosts.Contains(host)
        && string.Equals(projectId, Project, StringComparison.OrdinalIgnoreCase)
        && IsDirectChild(host, platformHost);

    private static bool IsDirectChild(string host, string platformHost) =>
        TerraScale.Hosting.AppOrigins.IsValidDomain(host)
        && host.IndexOf('.') is > 0 and var dot
        && string.Equals(host[(dot + 1)..], platformHost, StringComparison.OrdinalIgnoreCase);
}
