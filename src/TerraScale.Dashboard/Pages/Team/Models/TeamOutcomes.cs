using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Team.Models;

public sealed record InviteMemberInput(string Email, string Role);

public sealed record UpdateMemberRoleInput(string UserId, string Role);

public sealed record RemoveMemberInput(string UserId);

public sealed record RemoveMemberPreviewInput(string UserId, string Email);

public sealed record RemoveMemberPreview(
    string ProjectId,
    string UserId,
    string Email,
    bool Self,
    IReadOnlyList<MemberCredentialEntry> Revoked,
    IReadOnlyList<MemberCredentialEntry> Kept,
    string RemoveUrl);

public readonly union RemovePreviewOutcome(RemoveMemberPreview, ConsoleInvalid, ConsoleApiFailed);

public readonly record struct InviteAccepted(string ProjectId, string RedirectUrl);

public readonly record struct InviteAcceptFailed(DashboardError Error, int StatusCode);

public readonly union AcceptInviteFlowOutcome(InviteAccepted, InviteAcceptFailed);
