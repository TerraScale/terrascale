namespace TerraScale.Sdk;

public sealed partial class ProjectsClient
{
    public Task<ListMembersOutcome> ListMembersAsync(string projectId, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ProjectMembersResponse, ListMembersOutcome>(
            $"{ProjectPath(projectId)}/members",
            SdkWireJsonContext.Default.ProjectMembersResponse,
            static body => body,
            cancellationToken);

    public Task<InviteMemberOutcome> InviteMemberAsync(string projectId, string email, string role, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<InviteProjectMemberRequest, CreatedProjectInviteResponse, InviteMemberOutcome>(
            HttpMethod.Post,
            $"{ProjectPath(projectId)}/members/invite",
            new InviteProjectMemberRequest(email, role),
            SdkWireJsonContext.Default.InviteProjectMemberRequest,
            SdkWireJsonContext.Default.CreatedProjectInviteResponse,
            static body => body,
            cancellationToken);

    public Task<AcceptInviteOutcome> AcceptInviteAsync(string token, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<AcceptProjectInviteRequest, AcceptedProjectInviteResponse, AcceptInviteOutcome>(
            HttpMethod.Post,
            "projects/invites/accept",
            new AcceptProjectInviteRequest(token),
            SdkWireJsonContext.Default.AcceptProjectInviteRequest,
            SdkWireJsonContext.Default.AcceptedProjectInviteResponse,
            static body => body,
            cancellationToken);

    public Task<PreviewInviteOutcome> PreviewInviteAsync(string token, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<AcceptProjectInviteRequest, ProjectInvitePreview, PreviewInviteOutcome>(
            HttpMethod.Post,
            "projects/invites/preview",
            new AcceptProjectInviteRequest(token),
            SdkWireJsonContext.Default.AcceptProjectInviteRequest,
            SdkWireJsonContext.Default.ProjectInvitePreview,
            static body => body,
            cancellationToken);

    public Task<UpdateMemberRoleOutcome> UpdateMemberRoleAsync(string projectId, string userId, string role, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<UpdateProjectMemberRequest, ProjectMemberRoleResponse, UpdateMemberRoleOutcome>(
            HttpMethod.Patch,
            $"{ProjectPath(projectId)}/members/{SdkPath.Segment(userId)}",
            new UpdateProjectMemberRequest(role),
            SdkWireJsonContext.Default.UpdateProjectMemberRequest,
            SdkWireJsonContext.Default.ProjectMemberRoleResponse,
            static body => body,
            cancellationToken);

    public Task<RemoveMemberOutcome> RemoveMemberAsync(
        string projectId,
        string userId,
        bool revokeCreated = false,
        CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<RemovedMemberResponse, RemoveMemberOutcome>(
            revokeCreated
                ? $"{ProjectPath(projectId)}/members/{SdkPath.Segment(userId)}?revokeCreated=true"
                : $"{ProjectPath(projectId)}/members/{SdkPath.Segment(userId)}",
            SdkWireJsonContext.Default.RemovedMemberResponse,
            static body => body,
            cancellationToken);

    public Task<RemoveMemberOutcome> PreviewRemoveMemberAsync(string projectId, string userId, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<RemovedMemberResponse, RemoveMemberOutcome>(
            $"{ProjectPath(projectId)}/members/{SdkPath.Segment(userId)}/removal-preview",
            SdkWireJsonContext.Default.RemovedMemberResponse,
            static body => body,
            cancellationToken);

    public Task<RevokeInviteOutcome> RevokeInviteAsync(string projectId, string inviteId, CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<DeletedResponse, RevokeInviteOutcome>(
            $"{ProjectPath(projectId)}/invites/{SdkPath.Segment(inviteId)}",
            SdkWireJsonContext.Default.DeletedResponse,
            static body => body,
            cancellationToken);

    public Task<ListPageOutcome<AuditLogEntry>> ListAuditLogsAsync(
        string projectId,
        PageOptions page = default,
        string? action = null,
        CancellationToken cancellationToken = default) =>
        ListAuditLogsAsync(projectId, page, action, null, cancellationToken);

    public Task<ListPageOutcome<AuditLogEntry>> ListAuditLogsAsync(
        string projectId,
        PageOptions page,
        string? action,
        string? actionPrefix,
        CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ItemsResponse<AuditLogEntry>, ListPageOutcome<AuditLogEntry>>(
            WithPage($"{ProjectPath(projectId)}/audit", page, ("action", action), ("actionPrefix", actionPrefix)),
            SdkWireJsonContext.Default.ItemsResponseAuditLogEntry,
            static body => body.ToPage(),
            cancellationToken);
}
