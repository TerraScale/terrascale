using TerraScale.Dashboard.Pages.Apps.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Apps.ViewModels;

internal static class AppsViewModel
{
    internal static async ValueTask<AppsTabModel> LoadAsync(
        TerraScaleClient client,
        string projectId,
        ProjectInfo? initialProject,
        bool hostingEnabled,
        CancellationToken cancellationToken)
    {
        var hasInitial = initialProject?.Id == projectId;
        var projectTask = hasInitial ? null : client.Projects.GetProjectAsync(projectId, cancellationToken);
        var appsTask = hostingEnabled ? client.Apps.ListAsync(projectId, cancellationToken) : null;
        var databasesTask = DatabaseTargets.ChoicesAsync(client, projectId, null, null, cancellationToken);
        await Task.WhenAll(new Task?[] { projectTask, appsTask, databasesTask }.OfType<Task>());

        ProjectInfo project;
        if (hasInitial)
        {
            project = initialProject!;
        }
        else
        {
            var projectOutcome = await projectTask!;
            if (projectOutcome is ApiFailure projectFailure)
            {
                return new AppsTabModel(projectId, [], false, DashboardErrorMapper.Map(projectFailure));
            }

            project = projectOutcome switch
            {
                ProjectInfo info => info,
                ApiFailure => default!,
            };
        }

        var canManage = project.Role is ProjectRoles.Owner or ProjectRoles.Admin;
        var (databases, more) = OrdinaryOf(await databasesTask);
        return appsTask is null
            ? new AppsTabModel(project.Id, [], false, DashboardErrorMapper.Map(new ServiceUnavailable("hosting_disabled", "App hosting is disabled.", null)), Databases: databases) { MoreDatabases = more }
            : await appsTask switch
            {
                HostedAppList apps => new AppsTabModel(project.Id, apps.Items, canManage, Databases: databases) { MoreDatabases = more },
                ApiFailure failure => new AppsTabModel(project.Id, [], false, DashboardErrorMapper.Map(failure), databases) { MoreDatabases = more },
            };
    }

    private static (IReadOnlyList<string> Names, bool More) OrdinaryOf(DatabaseChoicesOutcome outcome) => outcome switch
    {
        DatabaseChoices choices => (
            [.. choices.Items.Where(static db => db.Tenant is null).Select(static db => db.Name)],
            choices.HasMore),
        ApiFailure => ([], true),
    };

    private static ConsoleCommandOutcome BindingProblemOf(DatabaseTargetOutcome outcome) => outcome switch
    {
        DatabaseTarget => new ConsoleInvalid("Choose a project database", "Apps can bind only ordinary project databases. Tenant databases are reached through the tenant APIs."),
        DatabaseMissing missing => new ConsoleInvalid("Database not found", $"No project database named {missing.Name} is available. Pick one from the list or create it under Databases."),
        ApiFailure failure => new ConsoleApiFailed(failure),
    };

    internal static async ValueTask<ConsoleCommandOutcome> DeployAsync(
        TerraScaleClient client, string projectId, DashboardForm form, IFormFile? file, CancellationToken cancellationToken)
    {
        var name = form["app"];
        var expected = form["expectedVersion"];
        var create = form["mode"] == "create";
        if (name.Length is < 1 or > 32 || !char.IsAsciiLetterLower(name[0]) || name[^1] == '-'
            || name.Any(c => !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '-'))
        {
            return new ConsoleInvalid("Check the app name", AppsTabModel.NameRule);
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
        if (access != "none" && !SchemaForms.IsName(database))
        {
            return new ConsoleInvalid("Check database access", "Database names start with a lowercase letter and use a-z, 0-9 or _.");
        }
        if (file is null || file.Length is < 8 or > DeployAppRequest.MaxComponentBytes)
        {
            return new ConsoleInvalid("Choose an app bundle", "Select a .wasm file of up to 4 MiB produced by ts build.");
        }
        if (file.Length == 8)
        {
            return new ConsoleInvalid("Invalid app bundle", "This file has a Wasm header but no code. Run ts build and choose the generated .wasm file.");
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
        if (access != "none"
            && await DatabaseTargets.ResolveAsync(client, projectId, database, null, cancellationToken) is var binding
            && binding is not DatabaseTarget { IsTenant: false })
        {
            return BindingProblemOf(binding);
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

        var typed = form[DashboardConfirm.NameField].Trim();
        if (!string.Equals(typed, name, StringComparison.Ordinal))
        {
            return new ConsoleInvalid(
                "Name does not match",
                typed.Length == 0 ? "Type the app name to confirm the deletion. Nothing was deleted." : $"The name you typed does not match '{name}'. Nothing was deleted.");
        }

        return await client.Apps.DeleteAsync(projectId, name, cancellationToken) switch
        {
            DeletedResponse => new ConsoleApplied(null, DashboardTones.Ok, $"{name} and its releases were permanently deleted.", "App deleted"),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }
}
