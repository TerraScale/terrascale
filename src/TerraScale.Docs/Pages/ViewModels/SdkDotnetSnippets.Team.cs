namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class SdkDotnetSnippets
{
    public const string Team = """
        var invite = await session.Projects.InviteMemberAsync(newProjectId, "grace@example.com", ProjectRoles.Viewer) switch
        {
            CreatedProjectInviteResponse created => created,
            ApiFailure failure => throw new InvalidOperationException(failure.Message),
        };
        Console.WriteLine(invite.AcceptUrl);

        using var grace = client.WithToken(graceSessionToken);
        await grace.Projects.AcceptInviteAsync(invite.Token);

        if (await session.Projects.ListMembersAsync(newProjectId) is ProjectMembersResponse team)
        {
            var viewer = team.Members.First(m => m.Role == ProjectRoles.Viewer);
            await session.Projects.UpdateMemberRoleAsync(newProjectId, viewer.UserId, ProjectRoles.Admin);
        }

        Console.WriteLine(await session.Projects.ListAuditLogsAsync(newProjectId, new PageOptions(50), action: "member.joined") switch
        {
            ItemPage<AuditLogEntry> page => string.Join('\n', page.Items.Select(e => $"{e.CreatedAt:u} {e.ActorLabel} {e.Action} {e.TargetId}")),
            ApiFailure failure => failure.Message,
        });
        """;
}
