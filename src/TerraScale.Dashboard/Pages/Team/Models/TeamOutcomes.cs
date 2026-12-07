using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Team.Models;

public sealed record InviteMemberInput(string Email, string Role);

public sealed record UpdateMemberRoleInput(string UserId, string Role);

public sealed record RemoveMemberInput(string UserId, bool RevokeCreated);

public readonly record struct TeamInviteRevealed(SecretReveal Reveal, string ResetFormId, string Tone, string Message, string Title);

public readonly record struct TeamMutated(string Tone, string Message, string Title);

public readonly record struct TeamRedirected(string Url);

public readonly record struct TeamValidationFailed(string Title, string Message);

public readonly record struct TeamApiFailed(ApiFailure Failure);

public readonly union TeamCommandOutcome(TeamInviteRevealed, TeamMutated, TeamRedirected, TeamValidationFailed, TeamApiFailed);

public readonly record struct InviteAccepted(string ProjectId, string RedirectUrl);

public readonly record struct InviteAcceptFailed(DashboardError Error, int StatusCode);

public readonly union AcceptInviteFlowOutcome(InviteAccepted, InviteAcceptFailed);
