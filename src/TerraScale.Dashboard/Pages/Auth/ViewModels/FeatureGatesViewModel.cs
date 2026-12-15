using TerraScale.Dashboard.Pages.Auth.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Auth.ViewModels;

internal static class FeatureGatesViewModel
{
    private static readonly string[] PlatformKeys = ["signups", "checkout", "create-projects", "create-databases", "create-webhooks"];

    internal static async ValueTask<FeatureGatesModel> LoadAsync(TerraScaleClient sdk, string projectId, string selectedKey, bool isPlatform, CancellationToken cancellationToken) =>
        await sdk.Auth.Features(projectId).ListAsync(cancellationToken) switch
        {
            IReadOnlyList<FeatureGate> items => new FeatureGatesModel(projectId, selectedKey, WithPlatformDefaults(items, isPlatform), IsPlatform: isPlatform),
            ApiFailure failure => new FeatureGatesModel(projectId, selectedKey, [], DashboardErrorMapper.Map(failure), IsPlatform: isPlatform),
        };

    private static IReadOnlyList<FeatureGate> WithPlatformDefaults(IReadOnlyList<FeatureGate> items, bool isPlatform) =>
        isPlatform
            ? [.. items.Concat(PlatformKeys.Where(key => items.All(item => item.Key != key)).Select(static key => new FeatureGate(key, true, []))).OrderBy(static gate => gate.Key, StringComparer.Ordinal)]
            : items;

    internal static async ValueTask<ConsoleCommandOutcome> ChangeAsync(TerraScaleClient sdk, string projectId, DashboardForm form, CancellationToken cancellationToken)
    {
        var client = sdk.Auth.Features(projectId);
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
                FeatureGateChanged => new ConsoleRedirected(AuthSections.Page(client.ProjectId, AuthSections.Features)),
                ApiFailure failure => new ConsoleApiFailed(failure),
            };
        }

        if (operation == "inherit")
        {
            return await client.EvaluateAsync(key, tenantId, cancellationToken) switch
            {
                FeatureEvaluation { Source: "missing" } => new ConsoleInvalid("Gate no longer exists", "Return to feature gates and refresh the list."),
                FeatureEvaluation { Source: "tenant" } => Applied(await client.RemoveOverrideAsync(key, tenantId, cancellationToken),
                    "Override removed", $"{tenantId} now inherits the default for {key}."),
                FeatureEvaluation => new ConsoleInvalid("Override already removed", $"{tenantId} already inherits the default for {key}."),
                ApiFailure failure => new ConsoleApiFailed(failure),
            };
        }

        if (!TryParseEnabled(form, out var enabled))
        {
            return new ConsoleInvalid("Choose a state", "Select Enabled or Disabled.");
        }

        var state = enabled ? "enabled" : "disabled";
        if (operation == "override")
        {
            return await client.EvaluateAsync(key, tenantId, cancellationToken) switch
            {
                FeatureEvaluation { Source: "missing" } decision => await OverrideForMissingAsync(sdk, projectId, key, tenantId, enabled, state, decision.Enabled, cancellationToken),
                FeatureEvaluation => Applied(await client.SetOverrideAsync(key, tenantId, enabled, cancellationToken),
                    "Override saved", $"{key} is {state} for {tenantId}.", FeatureGatesModel.OverrideForm),
                ApiFailure failure => new ConsoleApiFailed(failure),
            };
        }

        if (operation == "create")
        {
            return await client.CreateDefaultAsync(key, enabled, cancellationToken) switch
            {
                FeatureGateChanged => new ConsoleApplied(FeatureGatesModel.CreateForm, DashboardTones.Ok, $"{key} is {state} by default.", "Gate created"),
                ApiFailure { Code: "feature_already_exists" } => new ConsoleInvalid("Key already in use", $"Select {key} to change its default or add a tenant override."),
                ApiFailure failure => new ConsoleApiFailed(failure),
            };
        }

        if (operation == "default")
        {
            return await client.EvaluateAsync(key, cancellationToken: cancellationToken) switch
            {
                FeatureEvaluation { Source: "missing" } => await DefaultForMissingAsync(sdk, projectId, key, enabled, state, cancellationToken),
                FeatureEvaluation => Applied(await client.SetDefaultAsync(key, enabled, cancellationToken),
                    "Default updated", $"{key} is {state} by default."),
                ApiFailure failure => new ConsoleApiFailed(failure),
            };
        }

        return new ConsoleInvalid("Unknown change", "Reload feature gates and try again.");
    }

    private static async ValueTask<ConsoleCommandOutcome> DefaultForMissingAsync(TerraScaleClient sdk, string projectId, string key, bool enabled, string state, CancellationToken cancellationToken) =>
        await sdk.Projects.GetProjectAsync(projectId, cancellationToken) switch
        {
            ProjectInfo { IsPlatform: true } => Applied(await sdk.Auth.Features(projectId).SetDefaultAsync(key, enabled, cancellationToken),
                "Default updated", $"{key} is {state} by default."),
            ProjectInfo => new ConsoleInvalid("Gate no longer exists", "Return to feature gates and refresh the list."),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };

    private static async ValueTask<ConsoleCommandOutcome> OverrideForMissingAsync(TerraScaleClient sdk, string projectId, string key, string tenantId, bool enabled, string state, bool defaultEnabled, CancellationToken cancellationToken)
    {
        var client = sdk.Auth.Features(projectId);
        return await sdk.Projects.GetProjectAsync(projectId, cancellationToken) switch
        {
            ProjectInfo { IsPlatform: true } => await client.CreateDefaultAsync(key, defaultEnabled, cancellationToken) switch
            {
                FeatureGateChanged => Applied(await client.SetOverrideAsync(key, tenantId, enabled, cancellationToken),
                    "Override saved", $"{key} is {state} for {tenantId}.", FeatureGatesModel.OverrideForm),
                ApiFailure failure => new ConsoleApiFailed(failure),
            },
            ProjectInfo => new ConsoleInvalid("Gate no longer exists", "Return to feature gates and refresh the list."),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    private static bool TryParseEnabled(DashboardForm form, out bool enabled)
    {
        var values = form.All("enabled");
        if (values.Count == 0)
        {
            enabled = false;
            return false;
        }

        return bool.TryParse(values[^1], out enabled);
    }

    private static ConsoleCommandOutcome Applied(ChangeFeatureGateOutcome outcome, string title, string message, string? reset = null) =>
        outcome switch
        {
            FeatureGateChanged => new ConsoleApplied(reset, DashboardTones.Ok, message, title),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
}
