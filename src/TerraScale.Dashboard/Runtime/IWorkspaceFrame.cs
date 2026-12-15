using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Runtime;

internal interface IWorkspaceFrame
{
    ValueTask RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken);
}
