using System.Text;

namespace TerraScale.Sdk;

public static class ProjectRoles
{
    public const string Owner = "owner";
    public const string Admin = "admin";
    public const string Member = "member";
    public const string Viewer = "viewer";
}

public sealed record ProjectMemberInfo(string UserId, string Email, string Name, string Role, DateTimeOffset JoinedAt)
{
    public string? InvitedBy { get; init; }
}

public sealed record ProjectInviteInfo(
    string Id,
    string ProjectId,
    string Email,
    string Role,
    string InvitedBy,
    DateTimeOffset ExpiresAt,
    DateTimeOffset CreatedAt);

public sealed record ProjectMembersResponse(IReadOnlyList<ProjectMemberInfo> Members, IReadOnlyList<ProjectInviteInfo> Invites);

public sealed record InviteProjectMemberRequest(string Email, string Role);

public sealed record CreatedProjectInviteResponse(ProjectInviteInfo Invite, string Token, string AcceptUrl)
{
    public bool EmailQueued { get; init; }

    private bool PrintMembers(StringBuilder builder) => SdkRedaction.Print(
        builder,
        (nameof(Invite), Invite),
        (nameof(Token), SdkRedaction.Secret(Token)),
        (nameof(AcceptUrl), SdkRedaction.Secret(AcceptUrl)));
}

public sealed record AcceptProjectInviteRequest(string Token)
{
    private bool PrintMembers(StringBuilder builder) =>
        SdkRedaction.Print(builder, (nameof(Token), SdkRedaction.Secret(Token)));
}

public sealed record AcceptedProjectInviteResponse(string ProjectId, string Role);

public sealed record ProjectInvitePreview(string ProjectName, string Role, DateTimeOffset ExpiresAt);

public sealed record UpdateProjectMemberRequest(string Role);

public sealed record ProjectMemberRoleResponse(string ProjectId, string UserId, string Role);

public sealed record MemberCreatedCredentials(int ApiKeys, int Webhooks, int OAuthClients);

public sealed record MemberRevokedCredentials(int ApiKeys, int Webhooks, int OAuthClients);

public sealed record MemberCredentialEntry(string Kind, string Id, string Name);

public sealed record RemovedMemberResponse(
    bool Removed,
    string UserId,
    MemberCreatedCredentials CreatedCredentials,
    MemberRevokedCredentials RevokedCredentials)
{
    public IReadOnlyList<MemberCredentialEntry> Revoked { get; init; } = [];

    public IReadOnlyList<MemberCredentialEntry> Kept { get; init; } = [];
}

public sealed record AuditLogEntry(
    string Id,
    string ProjectId,
    string ActorType,
    string ActorId,
    string ActorLabel,
    string Action,
    string TargetType,
    string TargetId,
    DateTimeOffset CreatedAt)
{
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }

    public string? IpAddress { get; init; }
}

public readonly union ListMembersOutcome(ProjectMembersResponse, ApiFailure) : ISdkOutcome<ListMembersOutcome>
{
    static ListMembersOutcome ISdkOutcome<ListMembersOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union InviteMemberOutcome(CreatedProjectInviteResponse, ApiFailure) : ISdkOutcome<InviteMemberOutcome>
{
    static InviteMemberOutcome ISdkOutcome<InviteMemberOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union AcceptInviteOutcome(AcceptedProjectInviteResponse, ApiFailure) : ISdkOutcome<AcceptInviteOutcome>
{
    static AcceptInviteOutcome ISdkOutcome<AcceptInviteOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union PreviewInviteOutcome(ProjectInvitePreview, ApiFailure) : ISdkOutcome<PreviewInviteOutcome>
{
    static PreviewInviteOutcome ISdkOutcome<PreviewInviteOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union UpdateMemberRoleOutcome(ProjectMemberRoleResponse, ApiFailure) : ISdkOutcome<UpdateMemberRoleOutcome>
{
    static UpdateMemberRoleOutcome ISdkOutcome<UpdateMemberRoleOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union RemoveMemberOutcome(RemovedMemberResponse, ApiFailure) : ISdkOutcome<RemoveMemberOutcome>
{
    static RemoveMemberOutcome ISdkOutcome<RemoveMemberOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union RevokeInviteOutcome(DeletedResponse, ApiFailure) : ISdkOutcome<RevokeInviteOutcome>
{
    static RevokeInviteOutcome ISdkOutcome<RevokeInviteOutcome>.FromFailure(ApiFailure failure) => failure;
}
