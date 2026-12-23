using TerraScale.Dashboard.Pages.Transfers.Endpoints;
using TerraScale.Dashboard.Pages.Projects.Models;
using TerraScale.Dashboard.Pages.Projects.ViewModels;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Projects.Endpoints;

public sealed class ProjectsTransferEndpoint(DashboardTabScopes scopes, ProjectsViewModel viewModel) : ProjectsActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => ProjectTransferForm.Action;

    protected override async ValueTask<ProjectCommandOutcome> ExecuteCommandAsync(
        DashboardTabScope scope,
        DashboardForm form,
        CancellationToken cancellationToken)
    {
        var target = form["target"];
        var email = form["toEmail"].Trim();
        if (target.Length == 0 || email.Length is 0 or > 254 || !email.Contains('@', StringComparison.Ordinal))
        {
            return new ProjectValidationFailed("Enter the email address of the account that should receive the project.");
        }

        if (form["password"].Length == 0)
        {
            return new ProjectValidationFailed("Enter your password to confirm.");
        }

        var request = new StartProjectTransferRequest(
            target,
            email,
            form.Raw("confirmName").Trim(),
            ProjectTransferForm.Role(form["previousOwnerRole"]),
            form["note"].Trim() is { Length: > 0 } note ? note : null,
            form.Raw("password"),
            form["code"].Trim() is { Length: > 0 } code ? code : null);
        return await scope.Client.Projects.StartTransferAsync(request, cancellationToken) switch
        {
            ProjectTransferInfo started => new ProjectRedirected($"/transfers/{Uri.EscapeDataString(started.Id)}", null, false),
            ApiFailure failure => new ProjectFailed(target, TransferPages.Reason(failure)),
        };
    }
}

public static class ProjectTransferForm
{
    public const string Action = "transfer";

    public static string DialogIdFor(string projectId) => $"project-transfer-{projectId}";

    public static string? Role(string raw) => raw switch
    {
        PreviousOwnerRoles.Admin or PreviousOwnerRoles.Member or PreviousOwnerRoles.Viewer or PreviousOwnerRoles.Leave => raw,
        string => null,
    };
}
