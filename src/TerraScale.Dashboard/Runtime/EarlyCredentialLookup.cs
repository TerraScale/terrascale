using TerraScale.Dashboard.Pages;

namespace TerraScale.Dashboard.Runtime;

public enum EarlyCredentials
{
    Unknown,
    None,
    Some,
}

public static class EarlyCredentialLookup
{
    private const int MaxProjects = 5;

    public static async Task<EarlyCredentials> FindAsync(TerraScaleClient client, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        return await PagedListing.ProjectsAsync(client, cancellationToken) switch
        {
            IReadOnlyList<ProjectInfo> projects => await FindAsync(client, projects, cancellationToken),
            ApiFailure => EarlyCredentials.Unknown,
        };
    }

    public static async Task<EarlyCredentials> FindAsync(TerraScaleClient client, IReadOnlyList<ProjectInfo> projects, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(projects);
        if (projects.Count > MaxProjects)
        {
            return EarlyCredentials.Unknown;
        }

        var found = await Task.WhenAll(projects.Select(project => InProjectAsync(client, project.Id, cancellationToken)));
        return found.Contains(EarlyCredentials.Some) ? EarlyCredentials.Some
            : found.Contains(EarlyCredentials.Unknown) ? EarlyCredentials.Unknown
            : EarlyCredentials.None;
    }

    private static async Task<EarlyCredentials> InProjectAsync(TerraScaleClient client, string projectId, CancellationToken cancellationToken)
    {
        var keys = PagedListing.ApiKeysAsync(client, projectId, cancellationToken);
        var apps = PagedListing.OAuthClientsAsync(client, projectId, cancellationToken);
        var hooks = client.Webhooks(projectId).ListAsync(cancellationToken);
        await Task.WhenAll(keys, apps, hooks);
        var counts = new[]
        {
            await keys switch { IReadOnlyList<ApiKeyInfo> items => items.Count, ApiFailure failure => Missing(failure) },
            await apps switch { IReadOnlyList<OAuthClientInfo> items => items.Count, ApiFailure failure => Missing(failure) },
            await hooks switch { IReadOnlyList<WebhookInfo> items => items.Count, ApiFailure failure => Missing(failure) },
        };
        return counts.Any(static count => count > 0) ? EarlyCredentials.Some
            : counts.Any(static count => count < 0) ? EarlyCredentials.Unknown
            : EarlyCredentials.None;
    }

    private static int Missing(ApiFailure failure) => failure is Forbidden or NotFound ? 0 : -1;
}
