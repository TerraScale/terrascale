using TerraScale.Dashboard.Pages.Team.Models;

namespace TerraScale.Dashboard.Pages.Auth.Models;

internal static class AuthNotes
{
    public static string? Invitation(string next, string action) =>
        next.StartsWith(TeamRoutes.AcceptInviteRoute, StringComparison.Ordinal)
            ? $"{action} with the email address that got the invitation."
            : null;
}
