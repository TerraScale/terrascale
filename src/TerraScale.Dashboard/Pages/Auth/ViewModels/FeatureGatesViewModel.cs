using TerraScale.Dashboard.Pages.Auth.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Auth.ViewModels;

internal static class FeatureGatesViewModel
{
    internal static async ValueTask<FeatureGatesModel> LoadAsync(TerraScaleClient sdk, string projectId, string selectedKey, CancellationToken cancellationToken) =>
        await sdk.Projects.GetProjectAsync(projectId, cancellationToken) switch
        {
            ProjectInfo { IsPlatform: true, Role: not ProjectRoles.Owner } => new FeatureGatesModel(projectId, selectedKey, [], true, OwnerRequired),
            ProjectInfo project => await sdk.Auth.Features(projectId).ListAsync(cancellationToken) switch
            {
                IReadOnlyList<FeatureGate> items => new FeatureGatesModel(projectId, selectedKey, items, project.IsPlatform),
                ApiFailure failure => new FeatureGatesModel(projectId, selectedKey, [], project.IsPlatform, DashboardErrorMapper.Map(failure)),
            },
            ApiFailure failure => new FeatureGatesModel(projectId, selectedKey, [], Error: DashboardErrorMapper.Map(failure)),
        };

    private static readonly DashboardError OwnerRequired = new("Owner access required", "Only the platform owner can manage these gates.",
        StatusCodes.Status403Forbidden, DashboardTones.Warn, ApiErrorCodes.InsufficientRole, null);

    internal static async ValueTask<ConsoleCommandOutcome> ChangeAsync(TerraScaleClient sdk, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        await sdk.Projects.GetProjectAsync(projectId, cancellationToken) switch
        {
            ProjectInfo { IsPlatform: true, Role: not ProjectRoles.Owner } => new ConsoleInvalid(OwnerRequired.Title, OwnerRequired.Message),
            ProjectInfo { IsPlatform: true } when form["key"] == "signups" && form["operation"] is "inherit" or "override" =>
                new ConsoleInvalid("Global gate", "Signups can only be changed globally."),
            ProjectInfo project => await ApplyAsync(sdk.Auth.Features(projectId), form, project.IsPlatform, cancellationToken),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };

    private static async ValueTask<ConsoleCommandOutcome> ApplyAsync(FeatureGatesClient client, DashboardForm form, bool isPlatform, CancellationToken cancellationToken)
    {
        var key = form["key"];
        var operation = form["operation"];
        var tenantId = form["tenantId"];
        if (key.Length == 0)
        {
            return new ConsoleInvalid("Feature key required", "Enter the key your application checks.");
        }

        if (operation is ("override" or "inherit") && tenantId.Length == 0)
        {
            return new ConsoleInvalid("Tenant ID required", "Enter the tenant ID from your application.");
        }

        if (operation == "delete")
        {
            return await client.DeleteAsync(key, cancellationToken) switch
            {
                FeatureGateChanged => new ConsoleRedirected(DashboardTabs.PageUrl(FeatureGatesModel.Tab, client.ProjectId)),
                ApiFailure failure => new ConsoleApiFailed(failure),
            };
        }

        if (operation == "inherit")
        {
            return Applied(await client.RemoveOverrideAsync(key, tenantId, cancellationToken),
                "Override removed", $"{tenantId} now inherits the default for {key}.");
        }

        if (!bool.TryParse(form["enabled"], out var enabled))
        {
            return new ConsoleInvalid("Choose a state", "Select Enabled or Disabled.");
        }

        var state = enabled ? "enabled" : "disabled";
        if (operation == "create" && isPlatform && !FeatureGatesModel.PlatformKeys.Contains(key, StringComparer.Ordinal))
        {
            return new ConsoleInvalid("Unknown platform gate", "Choose a built-in feature.");
        }

        if (operation == "override")
        {
            return Applied(await client.SetOverrideAsync(key, tenantId, enabled, cancellationToken),
                "Override saved", $"{key} is {state} for {tenantId}.", FeatureGatesModel.OverrideForm);
        }

        if (operation is "create" or "default")
        {
            return await client.EvaluateAsync(key, cancellationToken: cancellationToken) switch
            {
                FeatureEvaluation { Source: "missing" } when operation != "create" =>
                    new ConsoleInvalid("Gate no longer exists", "Return to feature gates and refresh the list."),
                FeatureEvaluation { Source: not "missing" } when operation == "create" =>
                    new ConsoleInvalid("Key already in use", $"Open {key} to change its default or add a tenant override."),
                FeatureEvaluation => Applied(await client.SetDefaultAsync(key, enabled, cancellationToken),
                    operation == "create" ? "Gate created" : "Default updated", $"{key} is {state} by default.",
                    operation == "create" ? FeatureGatesModel.CreateForm : null),
                ApiFailure failure => new ConsoleApiFailed(failure),
            };
        }

        return new ConsoleInvalid("Unknown change", "Reload feature gates and try again.");
    }

    private static ConsoleCommandOutcome Applied(ChangeFeatureGateOutcome outcome, string title, string message, string? reset = null) =>
        outcome switch
        {
            FeatureGateChanged => new ConsoleApplied(reset, DashboardTones.Ok, message, title),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
}
