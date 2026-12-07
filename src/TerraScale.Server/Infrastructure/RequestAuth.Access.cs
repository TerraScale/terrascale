namespace TerraScale.Server.Infrastructure;

public sealed partial class RequestAuth
{
    private const string AccessItem = "ts.auth.access";

    private sealed record CachedAccess(string ProjectId, ProjectAccessOutcome Outcome);

    public async ValueTask<ProjectAccessOutcome> DecideProjectAccessAsync(
        HttpContext context,
        string? projectId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var key = projectId ?? string.Empty;
        if (context.Items.TryGetValue(AccessItem, out var cached) && cached is CachedAccess hit && string.Equals(hit.ProjectId, key, StringComparison.Ordinal))
        {
            return hit.Outcome;
        }

        var outcome = await EvaluateProjectAccessAsync(context, key, cancellationToken);
        var settled = outcome switch
        {
            AuthorizedProjectAccess => true,
            AccessDenied denied => denied.StatusCode < StatusCodes.Status500InternalServerError,
        };
        if (settled)
        {
            context.Items[AccessItem] = new CachedAccess(key, outcome);
        }

        return outcome;
    }
}
