using TerraScale.Dashboard.Pages.Databases.Models;
using TerraScale.Dashboard.Pages.Databases.ViewModels;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Databases.Endpoints;

public sealed class ProvisioningRetryEndpoint(DashboardTabScopes scopes, DatabasesViewModel viewModel) : DatabaseActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "tenancy/issues/retry";

    protected override async ValueTask<DatabaseCommandOutcome> RunAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(form);
        var id = form["issueId"];
        if (id.Length is 0 or > 128)
        {
            return new DatabaseValidationFailed("Select a setup issue to retry.");
        }

        return await scope.Client.Tenancy(projectId).RetryProvisioningAsync(id, cancellationToken) switch
        {
            ProvisioningIssue => new DatabaseMutated(string.Empty, "Retry requested", "Personal database setup will run again."),
            ApiFailure failure => new DatabaseApiFailed(string.Empty, failure),
        };
    }
}
