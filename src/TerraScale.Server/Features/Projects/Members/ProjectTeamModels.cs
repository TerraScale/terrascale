using TerraScale.Server.Features.Billing;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Members;

public sealed record ProjectMemberInfo(
    string UserId,
    string Email,
    string Name,
    string Role,
    DateTimeOffset JoinedAt,
    string? InvitedBy = null);

public sealed record ProjectInviteInfo(
    string Id,
    string ProjectId,
    string Email,
    string Role,
    string InvitedBy,
    DateTimeOffset ExpiresAt,
    DateTimeOffset CreatedAt);

public sealed record ProjectMembersResponse(IReadOnlyList<ProjectMemberInfo> Members, IReadOnlyList<ProjectInviteInfo> Invites);

public sealed record InviteProjectMemberRequest(string? Email, string? Role);

public sealed record CreatedProjectInviteResponse(ProjectInviteInfo Invite, string Token, string AcceptUrl, bool EmailQueued);

public sealed record AcceptProjectInviteRequest(string? Token);

public sealed record ProjectInvitePreview(string ProjectName, string Role, DateTimeOffset ExpiresAt);

public sealed record AcceptedProjectInviteResponse(string ProjectId, string Role);

public sealed record UpdateProjectMemberRequest(string? Role);

public sealed record ProjectMemberRoleResponse(string ProjectId, string UserId, string Role);

public sealed record ProjectMembership(
    string Id,
    string ProjectId,
    string UserId,
    ProjectRole Role,
    string? InvitedBy,
    DateTimeOffset CreatedAt)
{
    public string Grant { get; init; } = Id;
}

public readonly record struct ProjectNonMember(string ProjectId, string UserId);

public readonly record struct TeamStoreReady(int Collections);

public readonly record struct CreatedProjectInvite(ProjectInviteInfo Invite, string Token);

public readonly record struct InviteEmailMismatch(string Message);

public readonly record struct InviteRoleForbidden(string Message);

public readonly union TeamStoreInitOutcome(TeamStoreReady, SystemStorageError);

public readonly union MembershipLookupOutcome(ProjectMembership, ProjectNonMember, SystemStorageError);

public readonly union UserMembershipsOutcome(IReadOnlyList<ProjectMembership>, SystemStorageError);

public readonly union TeamMembersOutcome(IReadOnlyList<ProjectMemberInfo>, SystemStorageError);

public readonly union InviteListOutcome(IReadOnlyList<ProjectInviteInfo>, SystemStorageError);

public readonly union InviteLookupOutcome(ProjectInviteInfo, SystemNotFound, SystemStorageError);

public readonly union InviteCreateOutcome(CreatedProjectInvite, InviteRoleForbidden, SystemConflict, SystemValidation, SystemStorageError);

public readonly union InvitePreviewOutcome(ProjectInvitePreview, SystemNotFound, InviteEmailMismatch, SystemConflict, PlanLimitExceeded, SystemStorageError);

public readonly union InviteAcceptOutcome(AcceptedProjectInviteResponse, SystemNotFound, InviteEmailMismatch, SystemConflict, PlanLimitExceeded, SystemStorageError);

public readonly union MemberUpdateOutcome(ProjectMembership, SystemNotFound, SystemStorageError);
