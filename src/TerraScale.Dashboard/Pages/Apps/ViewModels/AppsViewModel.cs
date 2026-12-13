using TerraScale.Dashboard.Pages.Apps.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Apps.ViewModels;

internal static class AppsViewModel
{
    internal static async ValueTask<AppsTabModel> LoadAsync(TerraScaleClient client, string projectId, CancellationToken cancellationToken)
    {
        return await client.Projects.GetProjectAsync(projectId, cancellationToken) switch
        {
            ProjectInfo project => await LoadProjectAppsAsync(client, project, cancellationToken),
            ApiFailure failure => new AppsTabModel(projectId, [], false, DashboardErrorMapper.Map(failure)),
        };
    }

    private static async ValueTask<AppsTabModel> LoadProjectAppsAsync(TerraScaleClient client, ProjectInfo project, CancellationToken cancellationToken)
    {
        var appsTask = client.Apps.ListAsync(project.Id, cancellationToken);
        var databasesTask = PagedListing.DatabasesAsync(client, project.Id, cancellationToken);
        var canManage = project.Role is ProjectRoles.Owner or ProjectRoles.Admin;
        IReadOnlyList<string> databases = await databasesTask switch
        {
            IReadOnlyList<DatabaseInfo> items => [.. items.Select(static db => db.Name).OrderBy(static name => name, StringComparer.Ordinal)],
            ApiFailure => [],
        };
        return await appsTask switch
        {
            HostedAppList apps => new AppsTabModel(project.Id, apps.Items, canManage, Databases: databases),
            ApiFailure failure => new AppsTabModel(project.Id, [], false, DashboardErrorMapper.Map(failure), databases),
        };
    }

    internal static async ValueTask<ConsoleCommandOutcome> DeployAsync(
        TerraScaleClient client, string projectId, DashboardForm form, IFormFile? file, CancellationToken cancellationToken)
    {
        var name = form["app"];
        var expected = form["expectedVersion"];
        var create = form["mode"] == "create";
        if (name.Length is < 1 or > 32 || !char.IsAsciiLetterLower(name[0]) || name[^1] == '-'
            || name.Any(c => !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '-'))
        {
            return new ConsoleInvalid("Check the app name", "Use 1–32 lowercase letters, digits or hyphens. Begin with a letter and end with a letter or digit.");
        }
        if (form["mode"] is not ("create" or "update") || create != (expected.Length == 0))
        {
            return new ConsoleInvalid("Refresh Apps", "Review the active release before deploying.");
        }
        var access = form["access"];
        var database = form["database"];
        if (access is not ("none" or "read" or "write") || (access == "none") != (database.Length == 0))
        {
            return new ConsoleInvalid("Check database access", "Choose a project database and access level, or select no database access.");
        }
        if (file is null || file.Length is < 8 or > DeployAppRequest.MaxComponentBytes)
        {
            return new ConsoleInvalid("Choose an app bundle", "Select a .wasm file of up to 4 MiB produced by ts build.");
        }
        var bytes = new byte[file.Length];
        await using (var stream = file.OpenReadStream())
        {
            await stream.ReadExactlyAsync(bytes, cancellationToken);
        }
        if (!bytes.AsSpan().StartsWith("\0asm\r\0\u0001\0"u8))
        {
            return new ConsoleInvalid("Invalid app bundle", "Select the .wasm app bundle produced by ts build.");
        }
        var request = new DeployAppRequest(bytes, create ? null : expected, access == "none" ? null : database,
            ReadOnly: access == "read", CreateOnly: create).Compressed();
        if (request.Component.Length > DeployAppRequest.MaxPackageBytes)
        {
            return new ConsoleInvalid("App bundle too large", "The compressed bundle must fit within 1 MiB.");
        }
        return await client.Apps.DeployAsync(projectId, name, request, cancellationToken) switch
        {
            HostedAppInfo app => new ConsoleApplied(AppsTabModel.UploadId(create ? null : app.Name), DashboardTones.Ok,
                $"{app.Name} now runs version {AppsTabModel.ShortVersion(app.Version)}.", "App deployed"),
            ApiFailure { Code: "app_already_exists" } => new ConsoleInvalid("Name already in use", "Use Deploy release under the existing app or pick another name."),
            ApiFailure { Code: "database_binding_changed" } => new ConsoleInvalid("Database access changed", "Keep this bundle’s original database access or build a new version."),
            ApiFailure { Code: "app_limit" } => new ConsoleInvalid("Project app limit reached", "This project already has 10 apps."),
            ApiFailure failure when WorkspaceResponses.IsConflict(failure) => new ConsoleInvalid("The app changed", "Refresh Apps and review the active version."),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    internal static async ValueTask<ConsoleCommandOutcome> RollbackAsync(
        TerraScaleClient client,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken)
    {
        var name = form["app"];
        var version = form["version"];
        var expected = form["expectedVersion"];
        if (name.Length == 0 || version.Length == 0 || expected.Length == 0 || version == expected)
        {
            return new ConsoleInvalid("Choose a previous release", "Refresh Apps and select a release to roll back to.");
        }

        var request = new RollbackAppRequest(Version: version, ExpectedVersion: expected);
        return await client.Apps.RollbackAsync(projectId, name, request, cancellationToken) switch
        {
            HostedAppInfo app => new ConsoleApplied(null, DashboardTones.Ok, $"{app.Name} now runs version {AppsTabModel.ShortVersion(app.Version)}.", "App rolled back"),
            ApiFailure failure when WorkspaceResponses.IsConflict(failure) =>
                new ConsoleInvalid("The active release changed", "Refresh Apps and review the latest releases before rolling back."),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    internal static async ValueTask<ConsoleCommandOutcome> DeleteAsync(
        TerraScaleClient client,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken)
    {
        var name = form["app"];
        if (name.Length == 0)
        {
            return new ConsoleInvalid("Choose an app", "Refresh Apps and select an app to delete.");
        }

        return await client.Apps.DeleteAsync(projectId, name, cancellationToken) switch
        {
            DeletedResponse => new ConsoleApplied(null, DashboardTones.Ok, $"{name} and its releases were permanently deleted.", "App deleted"),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }
}
