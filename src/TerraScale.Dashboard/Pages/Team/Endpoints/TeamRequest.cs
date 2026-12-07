using TerraScale.Dashboard.Pages.Team.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Team.Endpoints;

internal static class TeamRequest
{
    public static string ActionOf(HttpContext context) => TeamRoutes.ActionOf(WorkspaceView.FromRequest(context, TeamRoutes.Key));
}
