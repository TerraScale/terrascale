using TerraScale.Dashboard.Pages.Audit.ViewModels;

namespace TerraScale.Dashboard.Runtime;

public sealed record EndedKey(string Id, string ProjectId, string Name, string Reason, DateTimeOffset At);

public readonly union EndedKeysOutcome(IReadOnlyList<EndedKey>, ApiFailure);

public static class EndedKeys
{
    public const string RevokedAction = "api_key.revoked";

    private const string CreatedAction = "api_key.created";
    private const string Settled = "none";
    private const int PageSize = 200;
    private const int MaxProjects = 20;

    public static readonly TimeSpan Window = TimeSpan.FromDays(30);

    private static readonly TimeSpan NothingFoundLifetime = TimeSpan.FromMinutes(10);

    public static async Task<IReadOnlyList<EndedKey>> OfProjectAsync(TerraScaleClient client, string projectId, DateTimeOffset now, CancellationToken cancellationToken) =>
        await RevokedAsync(client, projectId, now, static _ => true, cancellationToken) switch
        {
            IReadOnlyList<EndedKey> keys => keys,
            ApiFailure => [],
        };

    public static async Task<IReadOnlyList<EndedKey>> ByVerificationAsync(
        HttpContext context,
        TerraScaleClient client,
        DashboardUser user,
        IReadOnlyList<ProjectInfo> projects,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(projects);
        if (!user.Info.EmailVerified || string.Equals(DashboardCookies.Read(context, DashboardCookies.EndedKeys), Answer(user), StringComparison.Ordinal))
        {
            return [];
        }

        string[] managed = [.. projects.Where(static project => !project.IsPlatform && project.Role is ProjectRoles.Owner or ProjectRoles.Admin).Select(static project => project.Id).Take(MaxProjects)];
        var found = await Task.WhenAll(managed.Select(projectId => RevokedAsync(client, projectId, now, entry => EndedByVerification(entry, user.Id), cancellationToken)));
        var ended = new List<EndedKey>();
        var complete = true;
        foreach (var outcome in found)
        {
            switch (outcome)
            {
                case IReadOnlyList<EndedKey> keys:
                    ended.AddRange(keys);
                    break;
                case ApiFailure:
                    complete = false;
                    break;
            }
        }

        if (ended.Count > 0)
        {
            var last = ended.Max(static key => key.At);
            var replaced = await Task.WhenAll(managed.Select(projectId => MadeKeyAfterAsync(client, projectId, user.Id, last, cancellationToken)));
            if (!replaced.Contains(true))
            {
                return [.. ended.OrderByDescending(static key => key.At)];
            }
        }

        if (complete)
        {
            DashboardCookies.SetEndedKeys(context, Answer(user), NothingFoundLifetime);
        }

        return [];
    }

    public static void Close(HttpContext context, DashboardUser user)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (user.Info.EmailVerified)
        {
            DashboardCookies.SetEndedKeys(context, Answer(user), Window);
        }
    }

    private static string Answer(DashboardUser user) => $"{user.Id}.{Settled}";

    private static bool EndedByVerification(AuditLogEntry entry, string userId) =>
        AuditReasons.Is(entry, AuditReasons.EmailVerified)
        && entry.Metadata is { } details
        && details.TryGetValue("member", out var member)
        && string.Equals(member, userId, StringComparison.Ordinal);

    private static async Task<EndedKeysOutcome> RevokedAsync(
        TerraScaleClient client,
        string projectId,
        DateTimeOffset now,
        Func<AuditLogEntry, bool> wanted,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        return await client.Projects.ListAuditLogsAsync(projectId, new PageOptions(PageSize), RevokedAction, cancellationToken) switch
        {
            ItemPage<AuditLogEntry> page => (IReadOnlyList<EndedKey>)
            [
                .. page.Items
                    .Where(entry => entry.CreatedAt >= now - Window && wanted(entry))
                    .Select(static entry => new EndedKey(entry.TargetId, entry.ProjectId, NameOf(entry), AuditReasons.Describe(entry) ?? $"Revoked by {AuditNames.ActorLabelOf(entry)}", entry.CreatedAt)),
            ],
            ApiFailure failure => failure,
        };
    }

    private static string NameOf(AuditLogEntry entry) =>
        entry.Metadata is { } details && details.TryGetValue("name", out var name) && !string.IsNullOrWhiteSpace(name) ? name : entry.TargetId;

    private static async Task<bool> MadeKeyAfterAsync(TerraScaleClient client, string projectId, string userId, DateTimeOffset at, CancellationToken cancellationToken) =>
        await client.Projects.ListAuditLogsAsync(projectId, new PageOptions(PageSize), CreatedAction, cancellationToken) switch
        {
            ItemPage<AuditLogEntry> page => page.Items.Any(entry => entry.CreatedAt > at && string.Equals(entry.ActorId, userId, StringComparison.Ordinal)),
            ApiFailure => false,
        };
}
