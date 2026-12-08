using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Team.Models;

public sealed record InviteMemberInput(string Email, string Role);

public sealed record UpdateMemberRoleInput(string UserId, string Role);

public sealed record RemoveMemberInput(string UserId);

public readonly record struct InviteAccepted(string ProjectId, string RedirectUrl);

public readonly record struct InviteAcceptFailed(DashboardError Error, int StatusCode);

public readonly union AcceptInviteFlowOutcome(InviteAccepted, InviteAcceptFailed);
