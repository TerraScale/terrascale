using TerraScale.Dashboard.Pages.Apps.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Apps.ViewModels;

internal static class AppsViewModel
{
    internal static async ValueTask<AppsTabModel> LoadAsync(TerraScaleClient client, string projectId, CancellationToken cancellationToken) =>
        await client.Projects.GetProjectAsync(projectId, cancellationToken) switch
        {
            ProjectInfo project => await LoadProjectAsync(client, project, cancellationToken),
            ApiFailure failure => new AppsTabModel(projectId, [], false, null, [], DashboardErrorMapper.Map(failure)),
        };

    private static async Task<AppsTabModel> LoadProjectAsync(TerraScaleClient client, ProjectInfo project, CancellationToken ct)
    {
        var canManage = project.Role is ProjectRoles.Owner or ProjectRoles.Admin;
        var appsTask = client.Apps.ListAsync(project.Id, ct);
        var stacksTask = client.Stacks.ListAsync(project.Id, ct);
        var regionsTask = canManage ? client.Discovery.ListRegionsAsync(ct) : null;
        await Task.WhenAll(appsTask, stacksTask, regionsTask ?? Task.CompletedTask);
        var stacks = StacksOf(project, await stacksTask);
        IReadOnlyList<string> regions = regionsTask is null ? [] : await regionsTask switch
        {
            IReadOnlyList<RegionPeer> peers => [.. peers.Select(peer => peer.Region).Distinct(StringComparer.OrdinalIgnoreCase)],
            ApiFailure => [],
        };
        return await appsTask switch
        {
            HostedAppList apps => new AppsTabModel(project.Id, apps.Items, canManage, stacks, regions),
            ApiFailure failure => new AppsTabModel(project.Id, [], canManage, stacks, [], DashboardErrorMapper.Map(failure)),
        };
    }

    internal static async ValueTask<StacksPanelModel> LoadStacksAsync(TerraScaleClient client, string projectId, CancellationToken ct) =>
        await client.Projects.GetProjectAsync(projectId, ct) switch
        {
            ProjectInfo project => StacksOf(project, await client.Stacks.ListAsync(project.Id, ct)),
            ApiFailure failure => new StacksPanelModel(projectId, [], false, DashboardErrorMapper.Map(failure)),
        };

    private static StacksPanelModel StacksOf(ProjectInfo project, ListStacksOutcome outcome) => outcome switch
    {
        StackList stacks => new StacksPanelModel(project.Id, stacks.Items, project.Role is ProjectRoles.Owner or ProjectRoles.Admin),
        ApiFailure { Code: "compute_unavailable" } failure => new StacksPanelModel(project.Id, [], false, StackError(failure)),
        ApiFailure failure => new StacksPanelModel(project.Id, [], false, DashboardErrorMapper.Map(failure)),
    };

    private static DashboardError StackError(ApiFailure failure)
    {
        var mapped = DashboardErrorMapper.Map(failure);
        return string.IsNullOrWhiteSpace(failure.Message) ? mapped : mapped with { Message = failure.Message };
    }

    private static string FallbackMessage(ApiFailure failure, string fallback) =>
        string.IsNullOrWhiteSpace(failure.Message) ? fallback : failure.Message;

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
            return new ConsoleInvalid("Check database access", "Enter a project database and choose its access level, or clear the name and select no access.");
        }
        var regions = form.All("regions");
        var primary = form["primary"];
        if ((primary.Length == 0 && regions.Count > 0) || (!create && primary.Length > 0))
        {
            return new ConsoleInvalid("Check region placement", "Choose a primary region when creating the app. Later releases keep that placement.");
        }
        var placement = primary.Length == 0 ? null : new AppPlacement(
            [.. regions.Append(primary).Distinct(StringComparer.OrdinalIgnoreCase)], primary);
        if (file is null || file.Length is < 8 or > DeployAppRequest.MaxComponentBytes)
        {
            return new ConsoleInvalid("Choose a Wasm component", "Select a .wasm file of up to 4 MiB from ts build.");
        }
        var bytes = new byte[file.Length];
        await using (var stream = file.OpenReadStream())
        {
            await stream.ReadExactlyAsync(bytes, cancellationToken);
        }
        if (!bytes.AsSpan().StartsWith("\0asm\r\0\u0001\0"u8))
        {
            return new ConsoleInvalid("Invalid Wasm component", "Select the component produced by ts build.");
        }
        var request = new DeployAppRequest(bytes, create ? null : expected, access == "none" ? null : database,
            ReadOnly: access == "read", CreateOnly: create, Placement: placement).Compressed();
        if (request.Component.Length > DeployAppRequest.MaxPackageBytes)
        {
            return new ConsoleInvalid("Component too large", "The compressed deployment must fit within 1 MiB.");
        }
        return await client.Apps.DeployAsync(projectId, name, request, cancellationToken) switch
        {
            HostedAppInfo app => new ConsoleApplied(AppsTabModel.UploadId(create ? null : app.Name), DashboardTones.Ok,
                $"{app.Name} now runs version {AppsTabModel.ShortVersion(app.Version)}.", "App deployed"),
            ApiFailure { Code: "app_already_exists" } => new ConsoleInvalid("Name already in use", "Use Deploy a release under the existing app or pick another name."),
            ApiFailure { Code: "database_binding_changed" } => new ConsoleInvalid("Database access changed", "Keep this component’s original access or build a new version."),
            ApiFailure { Code: "app_limit" } => new ConsoleInvalid("Project app limit reached", "This project already has 10 apps."),
            ApiFailure failure when WorkspaceResponses.IsConflict(failure) => new ConsoleInvalid("The app changed", "Refresh Apps and review the active version."),
            ApiFailure failure => new ConsoleApiFailed(failure)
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

    internal static async ValueTask<ConsoleCommandOutcome> RollbackStackAsync(
        TerraScaleClient client, string projectId, DashboardForm form, CancellationToken cancellationToken)
    {
        var name = form["stack"];
        var version = form["version"];
        var expected = form["expectedVersion"];
        if (name.Length is < 1 or > 32 || !char.IsAsciiLetterLower(name[0]) || name[^1] == '-'
            || name.Any(c => !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '-')
            || version.Length != 64 || expected.Length != 64 || version == expected
            || !version.All(char.IsAsciiHexDigitLower) || !expected.All(char.IsAsciiHexDigitLower))
        {
            return new ConsoleInvalid("Choose a previous release", "Refresh Apps and select a Stack release to restore.");
        }

        var request = new RollbackStackRequest(Version: version, ExpectedVersion: expected);
        return await client.Stacks.RollbackAsync(projectId, name, request, cancellationToken) switch
        {
            StackInfo { Status: "deploying" } stack => new ConsoleApplied(null, DashboardTones.Info,
                $"Starting {AppsTabModel.ShortVersion(stack.Version)} for {stack.Name}. Follow readiness by region.", "Rollback requested"),
            StackInfo stack => new ConsoleApplied(null, DashboardTones.Info,
                $"{stack.Name} targets {AppsTabModel.ShortVersion(stack.Version)}. Check region status for availability.", "Stack updated"),
            ApiFailure { Code: "stack_conflict" } => new ConsoleInvalid("The Stack changed", "Refresh Apps and review the latest releases before rolling back."),
            ApiFailure { Code: "stack_stopping" } failure => new ConsoleInvalid("Stack is shutting down", FallbackMessage(failure, "Wait for shutdown to finish before changing releases.")),
            ApiFailure { Code: "invalid_stack" } failure => new ConsoleInvalid("Cannot restore this release", FallbackMessage(failure, "Check the release configuration and try again.")),
            ApiFailure { Code: "stack_capacity" } failure => new ConsoleInvalid("More capacity needed", FallbackMessage(failure, "More compute capacity is needed for this release.")),
            ApiFailure { Code: "compute_unavailable" } failure => new ConsoleInvalid("Compute unavailable", FallbackMessage(failure, "Dedicated compute is currently unavailable. Check status before retrying.")),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }
}
