using TerraScale.Dashboard.Pages.Admin.Models;
using TerraScale.Dashboard.Pages.Auth.ViewModels;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Admin.ViewModels;

public readonly record struct AdminOwner(ProjectInfo Project);

public readonly record struct AdminDenied;

public readonly union AdminAccessOutcome(AdminOwner, AdminDenied, ApiFailure);

internal static class AdminTabViewModel
{
    private const string AuditPrefix = "feature.";
    private const int OwnerIdMaxLength = 128;

    internal static async ValueTask<AdminAccessOutcome> AuthorizeAsync(DashboardTabScope scope, string platformProjectId, CancellationToken cancellationToken)
    {
        if (scope.InitialProject is { } initial && Owns(initial, scope.User, platformProjectId))
        {
            return new AdminOwner(initial);
        }

        return await scope.Client.Projects.GetProjectAsync(platformProjectId, cancellationToken) switch
        {
            ProjectInfo project when Owns(project, scope.User, platformProjectId) => new AdminOwner(project),
            ProjectInfo => new AdminDenied(),
            ApiFailure failure when failure is NotFound or Forbidden => new AdminDenied(),
            ApiFailure failure => failure,
        };
    }

    private static bool Owns(ProjectInfo project, DashboardUser user, string platformProjectId) =>
        project is { IsPlatform: true, Role: ProjectRoles.Owner }
        && string.Equals(project.Id, platformProjectId, StringComparison.Ordinal)
        && string.Equals(project.OwnerId, user.Id, StringComparison.Ordinal);

    internal static async ValueTask<AdminTabModel> LoadAsync(DashboardTabScope scope, string platformProjectId, WorkspaceView view, CancellationToken cancellationToken)
    {
        var selected = view[AdminTabModel.GateQuery];
        var showAudit = string.Equals(view[AdminTabModel.AuditQuery], "1", StringComparison.Ordinal) && selected.Length == 0;
        var lookup = view[AdminTabModel.OwnerQuery];
        lookup = lookup.Length > OwnerIdMaxLength ? lookup[..OwnerIdMaxLength] : lookup;
        var empty = new AdminTabModel(platformProjectId, string.Empty, selected, lookup)
        {
            ShowAudit = showAudit,
            LookupOwnerInvalid = lookup.Length > 0 && ValidateOwner(lookup) is not null,
        };
        return await AuthorizeAsync(scope, platformProjectId, cancellationToken) switch
        {
            AdminOwner owner => await LoadOwnerAsync(scope, empty with { OwnerId = owner.Project.OwnerId }, cancellationToken),
            ApiFailure failure => empty with { Error = DashboardErrorMapper.Map(failure) },
            AdminDenied => empty with { Denied = true },
        };
    }

    private static async ValueTask<AdminTabModel> LoadOwnerAsync(DashboardTabScope scope, AdminTabModel model, CancellationToken cancellationToken)
    {
        var platformProjectId = model.ProjectId;
        var features = scope.Client.Auth.Features(platformProjectId);
        var gatesTask = features.ListAsync(cancellationToken);
        var auditLimit = model.ShowAudit ? AdminTabModel.FullAuditCount : AdminTabModel.AuditCount;
        var auditTask = scope.Client.Projects.ListAuditLogsAsync(platformProjectId, new PageOptions(auditLimit), null, AuditPrefix, cancellationToken);
        await Task.WhenAll(gatesTask, auditTask);
        model = await gatesTask switch
        {
            IReadOnlyList<FeatureGate> items => model with
            {
                Gates = Merge(items),
                OtherGateCount = items.Count(static item => PlatformGates.Find(item.Key) is null),
            },
            ApiFailure failure => model with { Error = DashboardErrorMapper.Map(failure) },
        };
        return await auditTask switch
        {
            ItemPage<AuditLogEntry> page => model with { Audit = page.Items },
            ApiFailure failure => model with { AuditError = DashboardErrorMapper.Map(failure) },
        };
    }

    private static IReadOnlyList<AdminGate> Merge(IReadOnlyList<FeatureGate> items) =>
        [.. PlatformGates.All.Select(definition => items.FirstOrDefault(item => string.Equals(item.Key, definition.Key, StringComparison.Ordinal)) switch
        {
            { } saved => new AdminGate(definition, true, saved.Enabled, saved.Overrides),
            null => new AdminGate(definition, false, definition.EnabledWhenMissing, []),
        })];

    internal static async ValueTask<ConsoleCommandOutcome> ChangeAsync(DashboardTabScope scope, string platformProjectId, DashboardForm form, CancellationToken cancellationToken)
    {
        return await AuthorizeAsync(scope, platformProjectId, cancellationToken) switch
        {
            AdminOwner => await ChangeOwnerAsync(scope, platformProjectId, form, cancellationToken),
            AdminDenied => new ConsoleInvalid("Owner access required", "Only the verified platform owner can change platform gates."),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    private static async ValueTask<ConsoleCommandOutcome> ChangeOwnerAsync(DashboardTabScope scope, string platformProjectId, DashboardForm form, CancellationToken cancellationToken)
    {
        var operation = form["operation"];
        if (PlatformGates.Find(form["key"]) is not { } definition)
        {
            return new ConsoleInvalid("Unknown platform gate", "Reload the admin page and choose one of the built-in gates.");
        }

        if (operation is "override" or "inherit")
        {
            if (!definition.AllowsOverrides)
            {
                return new ConsoleInvalid("Signups has no overrides", "Signups applies to everyone. Change its default instead.");
            }

            if (ValidateOwner(form["tenantId"]) is { } invalid)
            {
                return invalid;
            }
        }

        if (operation == "reset")
        {
            return await scope.Client.Auth.Features(platformProjectId).DeleteAsync(definition.Key, cancellationToken) switch
            {
                FeatureGateChanged => new ConsoleApplied(null, DashboardTones.Ok,
                    $"{definition.Label} is {AdminTabModel.State(definition.EnabledWhenMissing).ToLowerInvariant()} by default with no owner overrides.", "Gate reset"),
                ApiFailure failure => new ConsoleApiFailed(failure),
            };
        }

        return operation is "default" or "override" or "inherit"
            ? await FeatureGatesViewModel.ChangeAsync(scope.Client, platformProjectId, form, cancellationToken)
            : new ConsoleInvalid("Unknown change", "Reload the admin page and try again.");
    }

    private static ConsoleInvalid? ValidateOwner(string ownerId) =>
        ownerId.Length switch
        {
            0 => new ConsoleInvalid("Owner ID required", "Enter the user ID of the account owner."),
            > OwnerIdMaxLength => new ConsoleInvalid("Owner ID too long", $"Owner IDs are at most {OwnerIdMaxLength} characters."),
            _ when !char.IsAsciiLetterOrDigit(ownerId[0]) || !ownerId.All(static c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or ':' or '-') =>
                new ConsoleInvalid("Check the owner ID", "Owner IDs start with a letter or number and use letters, numbers, dots, underscores, hyphens or colons."),
            _ => null,
        };
}
