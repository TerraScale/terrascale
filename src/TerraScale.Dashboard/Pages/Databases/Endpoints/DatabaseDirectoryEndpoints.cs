using TerraScale.Dashboard.Pages.Databases.Models;
using TerraScale.Dashboard.Pages.Databases.ViewModels;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Databases.Endpoints;

internal static class DirectoryForms
{
    public const string AttributeKeys = "attrKeys";
    public const string AttributePrefix = "attr.";

    public static string Selected(WorkspaceView view) => view[DatabasesRoutes.DatabaseField];

    public static bool Flag(DashboardForm form, string name) =>
        string.Equals(form[name], "true", StringComparison.OrdinalIgnoreCase) || string.Equals(form[name], "on", StringComparison.OrdinalIgnoreCase);

    public static IReadOnlyDictionary<string, string> Attributes(DashboardForm form, string type)
    {
        var prefix = $"{type}.";
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in form.All(AttributeKeys).Where(key => key.StartsWith(prefix, StringComparison.Ordinal)))
        {
            if (form[$"{AttributePrefix}{key}"] is { Length: > 0 } value)
            {
                result[key[prefix.Length..]] = value;
            }
        }

        return result;
    }

    public static string Tenant(DashboardForm form, WorkspaceView view) =>
        form["tenantId"] is { Length: > 0 } posted ? posted : view[DatabasesRoutes.TenantField];
}

public sealed class TenancySettingsEndpoint(DashboardTabScopes scopes, DatabasesViewModel viewModel) : DatabaseActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "tenancy/settings";

    protected override ValueTask<DatabaseCommandOutcome> RunAsync(DashboardTabScope scope, string projectId, DashboardForm form, WorkspaceView view, CancellationToken cancellationToken) =>
        DatabasesViewModel.SetTenancyAsync(
            scope.Client,
            projectId,
            DirectoryForms.Selected(view),
            new TenancyOptInInput(DirectoryForms.Flag(form, "enabled"), DirectoryForms.Flag(form, "personal")),
            cancellationToken);
}

public sealed class TenantTypeSaveEndpoint(DashboardTabScopes scopes, DatabasesViewModel viewModel) : DatabaseActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "tenancy/types/save";

    protected override bool ToastOnly => true;

    protected override ValueTask<DatabaseCommandOutcome> RunAsync(DashboardTabScope scope, string projectId, DashboardForm form, WorkspaceView view, CancellationToken cancellationToken) =>
        DatabasesViewModel.SaveTenantTypeAsync(
            scope.Client,
            projectId,
            DirectoryForms.Selected(view),
            new TenantTypeInput(form["originalKey"], form["key"], form["label"], form.Raw("fields"), form.Raw("databases")),
            cancellationToken);
}

public sealed class TenantTypeDeleteEndpoint(DashboardTabScopes scopes, DatabasesViewModel viewModel) : DatabaseActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "tenancy/types/delete";

    protected override ValueTask<DatabaseCommandOutcome> RunAsync(DashboardTabScope scope, string projectId, DashboardForm form, WorkspaceView view, CancellationToken cancellationToken) =>
        DatabasesViewModel.DeleteTenantTypeAsync(scope.Client, projectId, DirectoryForms.Selected(view), form["key"], cancellationToken);
}

public sealed class TenantEnsureEndpoint(DashboardTabScopes scopes, DatabasesViewModel viewModel) : DatabaseActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "tenants/ensure";

    protected override bool ToastOnly => true;

    protected override ValueTask<DatabaseCommandOutcome> RunAsync(DashboardTabScope scope, string projectId, DashboardForm form, WorkspaceView view, CancellationToken cancellationToken)
    {
        var type = form["type"];
        return DatabasesViewModel.EnsureTenantAsync(
            scope.Client,
            projectId,
            DirectoryForms.Selected(view),
            new EnsureTenantInput(type, form["externalId"], form["displayName"], DirectoryForms.Attributes(form, type)),
            cancellationToken);
    }
}

public sealed class TenantProvisionEndpoint(DashboardTabScopes scopes, DatabasesViewModel viewModel) : DatabaseActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "tenants/provision";

    protected override ValueTask<DatabaseCommandOutcome> RunAsync(DashboardTabScope scope, string projectId, DashboardForm form, WorkspaceView view, CancellationToken cancellationToken) =>
        DatabasesViewModel.ProvisionDefaultsAsync(scope.Client, projectId, DirectoryForms.Selected(view), DirectoryForms.Tenant(form, view), cancellationToken);
}

public sealed class TenantDatabaseCreateEndpoint(DashboardTabScopes scopes, DatabasesViewModel viewModel) : DatabaseActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "tenants/databases/create";

    protected override bool ToastOnly => true;

    protected override ValueTask<DatabaseCommandOutcome> RunAsync(DashboardTabScope scope, string projectId, DashboardForm form, WorkspaceView view, CancellationToken cancellationToken) =>
        DatabasesViewModel.CreateTenantDatabaseAsync(
            scope.Client,
            projectId,
            DirectoryForms.Selected(view),
            new TenantDatabaseInput(
                DirectoryForms.Tenant(form, view),
                form["name"],
                form["environment"],
                form["service"],
                form["template"],
                form.All("regions"),
                form["consistency"] is { Length: > 0 } consistency ? consistency : null),
            cancellationToken);
}

public sealed class TenantDatabaseRetryEndpoint(DashboardTabScopes scopes, DatabasesViewModel viewModel) : DatabaseActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "tenants/databases/retry";

    protected override ValueTask<DatabaseCommandOutcome> RunAsync(DashboardTabScope scope, string projectId, DashboardForm form, WorkspaceView view, CancellationToken cancellationToken) =>
        DatabasesViewModel.RetryTenantDatabaseAsync(scope.Client, projectId, DirectoryForms.Selected(view), form["database"], cancellationToken);
}

public sealed class DatabasePinEndpoint(DashboardTabScopes scopes, DatabasesViewModel viewModel) : DatabaseActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "pins/add";

    protected override ValueTask<DatabaseCommandOutcome> RunAsync(DashboardTabScope scope, string projectId, DashboardForm form, WorkspaceView view, CancellationToken cancellationToken) =>
        DatabasesViewModel.PinAsync(scope.Client, projectId, DirectoryForms.Selected(view), form["database"], true, cancellationToken);
}

public sealed class DatabaseUnpinEndpoint(DashboardTabScopes scopes, DatabasesViewModel viewModel) : DatabaseActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "pins/remove";

    protected override ValueTask<DatabaseCommandOutcome> RunAsync(DashboardTabScope scope, string projectId, DashboardForm form, WorkspaceView view, CancellationToken cancellationToken) =>
        DatabasesViewModel.PinAsync(scope.Client, projectId, DirectoryForms.Selected(view), form["database"], false, cancellationToken);
}

public sealed class DatabaseRecentsClearEndpoint(DashboardTabScopes scopes, DatabasesViewModel viewModel) : DatabaseActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "recents/clear";

    protected override ValueTask<DatabaseCommandOutcome> RunAsync(DashboardTabScope scope, string projectId, DashboardForm form, WorkspaceView view, CancellationToken cancellationToken) =>
        DatabasesViewModel.ClearRecentsAsync(scope.Client, projectId, DirectoryForms.Selected(view), cancellationToken);
}

public sealed class DirectoryViewSaveEndpoint(DashboardTabScopes scopes, DatabasesViewModel viewModel) : DatabaseActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "views/save";

    protected override bool ToastOnly => true;

    protected override ValueTask<DatabaseCommandOutcome> RunAsync(DashboardTabScope scope, string projectId, DashboardForm form, WorkspaceView view, CancellationToken cancellationToken) =>
        DatabasesViewModel.SaveViewAsync(
            scope.Client,
            projectId,
            DirectoryForms.Selected(view),
            new SavedViewInput(form["name"], view[DatabasesRoutes.SearchField], view[DatabasesRoutes.TenantField], DirectoryForms.Flag(form, "makeDefault")),
            cancellationToken);
}

public sealed class DirectoryViewDeleteEndpoint(DashboardTabScopes scopes, DatabasesViewModel viewModel) : DatabaseActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "views/delete";

    protected override ValueTask<DatabaseCommandOutcome> RunAsync(DashboardTabScope scope, string projectId, DashboardForm form, WorkspaceView view, CancellationToken cancellationToken) =>
        DatabasesViewModel.DeleteViewAsync(scope.Client, projectId, DirectoryForms.Selected(view), form["viewId"], cancellationToken);
}

public sealed class DirectoryViewDefaultEndpoint(DashboardTabScopes scopes, DatabasesViewModel viewModel) : DatabaseActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "views/default";

    protected override ValueTask<DatabaseCommandOutcome> RunAsync(DashboardTabScope scope, string projectId, DashboardForm form, WorkspaceView view, CancellationToken cancellationToken) =>
        DatabasesViewModel.SetDefaultViewAsync(scope.Client, projectId, DirectoryForms.Selected(view), form["viewId"], cancellationToken);
}
