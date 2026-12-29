using TerraScale.Dashboard.Pages.Admin.Models;
using TerraScale.Dashboard.Pages.Auth.ViewModels;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Admin.ViewModels;

public readonly record struct AdminOwner(ProjectInfo Project);

public readonly record struct AdminDenied;

public readonly union AdminAccessOutcome(AdminOwner, AdminDenied, ApiFailure);

public readonly union FindOwnerOutcome(UserInfo, ConsoleInvalid, ApiFailure);

internal static class AdminTabViewModel
{
    private const string AuditPrefix = "feature.,project_plan.,app.suspended,app.resumed,project_apps.";
    private const int OwnerIdMaxLength = 128;
    private const int OwnerInputMaxLength = 320;
    private const int AccountBatch = 500;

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

    internal static ValueTask<AdminTabModel> LoadAsync(DashboardTabScope scope, string platformProjectId, WorkspaceView view, CancellationToken cancellationToken) =>
        LoadAsync(scope, platformProjectId, view, options: null, httpFactory: null, cancellationToken);

    internal static async ValueTask<AdminTabModel> LoadAsync(
        DashboardTabScope scope,
        string platformProjectId,
        WorkspaceView view,
        DashboardOptions? options,
        IHttpClientFactory? httpFactory,
        CancellationToken cancellationToken)
    {
        var selected = view[AdminTabModel.GateQuery];
        var showAudit = string.Equals(view[AdminTabModel.AuditQuery], "1", StringComparison.Ordinal) && selected.Length == 0;
        var lookup = view[AdminTabModel.OwnerQuery];
        lookup = lookup.Length > OwnerInputMaxLength ? lookup[..OwnerInputMaxLength] : lookup;
        var empty = new AdminTabModel(platformProjectId, string.Empty, selected, string.Empty)
        {
            ShowAudit = showAudit,
            LookupInput = lookup,
        };
        return await AuthorizeAsync(scope, platformProjectId, cancellationToken) switch
        {
            AdminOwner owner => await LoadOwnerAsync(scope, empty with { OwnerId = owner.Project.OwnerId }, options, httpFactory, cancellationToken),
            ApiFailure failure => empty with { Error = DashboardErrorMapper.Map(failure) },
            AdminDenied => empty with { Denied = true },
        };
    }

    private static async ValueTask<AdminTabModel> LoadOwnerAsync(
        DashboardTabScope scope,
        AdminTabModel model,
        DashboardOptions? options,
        IHttpClientFactory? httpFactory,
        CancellationToken cancellationToken)
    {
        var platformProjectId = model.ProjectId;
        var features = scope.Client.Auth.Features(platformProjectId);
        var gatesTask = features.ListAsync(cancellationToken);
        var projectPlansTask = scope.Client.Billing.ListProjectPlanOverridesAsync(cancellationToken);
        var projectsTask = scope.Client.Projects.ListAsync(cancellationToken);
        var plansTask = scope.Client.Billing.ListPlansAsync(cancellationToken);
        var auditLimit = model.ShowAudit ? AdminTabModel.FullAuditCount : AdminTabModel.AuditCount;
        var auditTask = scope.Client.Projects.ListAuditLogsAsync(platformProjectId, new PageOptions(auditLimit), null, AuditPrefix, cancellationToken);
        var suspensionsTask = options is not null
            ? AdminSuspensionsViewModel.ListAsync(scope, options, httpFactory, cancellationToken).AsTask()
            : Task.FromResult<AdminSuspensionsLoadOutcome>(new AdminSuspensionsLoaded([]));
        await Task.WhenAll(gatesTask, projectPlansTask, projectsTask, plansTask, auditTask, suspensionsTask);
        model = await gatesTask switch
        {
            IReadOnlyList<FeatureGate> items => model with
            {
                Gates = Merge(items, scope.User.Products.Functions),
                OtherGateCount = items.Count(static item => PlatformGates.Find(item.Key) is null),
            },
            ApiFailure failure => model with { Error = DashboardErrorMapper.Map(failure) },
        };
        model = await projectPlansTask switch
        {
            IReadOnlyList<ProjectPlanOverrideInfo> overrides => model with { ProjectPlans = overrides },
            ApiFailure failure => model with { ProjectPlansError = DashboardErrorMapper.Map(failure) },
        };
        model = await plansTask switch
        {
            IReadOnlyList<BillingPlan> plans => model with { PlanChoices = ProjectPlanChoices.From(plans) },
            ApiFailure => model,
        };
        model = await projectsTask switch
        {
            IReadOnlyList<ProjectInfo> projects => model with { ProjectRows = Rows(projects, model.ProjectPlans) },
            ApiFailure failure => model with { ProjectRows = Rows([], model.ProjectPlans), ProjectRowsError = DashboardErrorMapper.Map(failure) },
        };
        model = await auditTask switch
        {
            ItemPage<AuditLogEntry> page => model with { Audit = page.Items },
            ApiFailure failure => model with { AuditError = DashboardErrorMapper.Map(failure) },
        };
        model = await suspensionsTask switch
        {
            AdminSuspensionsLoaded loaded => model with { Suspensions = loaded.Items },
            AdminSuspensionsLoadFailed failed => model with { SuspensionsError = failed.Error },
        };
        return await WithAccountsAsync(scope, model, cancellationToken);
    }

    private static IReadOnlyList<AdminProjectPlanRow> Rows(IReadOnlyList<ProjectInfo> projects, IReadOnlyList<ProjectPlanOverrideInfo> overrides)
    {
        var byProject = overrides.ToDictionary(static item => item.ProjectId, StringComparer.Ordinal);
        var rows = projects
            .Where(static project => !project.IsPlatform)
            .Select(project => new AdminProjectPlanRow(project.Id, project.Name, project.OwnerId, byProject.GetValueOrDefault(project.Id)))
            .ToList();
        var listed = rows.Select(static row => row.ProjectId).ToHashSet(StringComparer.Ordinal);
        rows.AddRange(overrides
            .Where(item => !listed.Contains(item.ProjectId))
            .Select(static item => new AdminProjectPlanRow(item.ProjectId, item.ProjectName ?? item.ProjectId, item.OwnerId, item)));
        return [.. rows.OrderBy(static row => row.Name, StringComparer.Ordinal).ThenBy(static row => row.ProjectId, StringComparer.Ordinal)];
    }

    private static async ValueTask<AdminTabModel> WithAccountsAsync(DashboardTabScope scope, AdminTabModel model, CancellationToken cancellationToken)
    {
        var found = new Dictionary<string, UserInfo>(StringComparer.Ordinal);
        var owners = model.Gates.SelectMany(static gate => gate.Overrides).Select(static item => item.TenantId)
            .Concat(model.Audit.Select(AdminTabModel.AuditOwner).OfType<string>())
            .Where(static owner => owner.Length > 0)
            .Distinct(StringComparer.Ordinal);
        foreach (var batch in owners.Chunk(AccountBatch))
        {
            switch (await scope.Client.Auth.FindAccountsAsync(batch, cancellationToken))
            {
                case IReadOnlyList<UserInfo> accounts:
                    Add(found, accounts);
                    break;
                case ApiFailure:
                    model = model with { AccountsKnown = false };
                    break;
            }
        }

        if (model.LookupInput.Length > 0)
        {
            model = await FindOwnerAsync(scope.Client, model.LookupInput, cancellationToken) switch
            {
                UserInfo owner => With(found, model, owner),
                ConsoleInvalid invalid => model with { LookupProblem = invalid.Message },
                ApiFailure failure => model with { LookupProblem = DashboardErrorMapper.Map(failure).Message },
            };
        }

        return model with { Accounts = found };
    }

    private static AdminTabModel With(Dictionary<string, UserInfo> found, AdminTabModel model, UserInfo owner)
    {
        Add(found, [owner]);
        return model with { LookupOwner = owner.Id };
    }

    private static void Add(Dictionary<string, UserInfo> found, IReadOnlyList<UserInfo> accounts)
    {
        foreach (var account in accounts)
        {
            found[account.Id] = account;
        }
    }

    private static async ValueTask<FindOwnerOutcome> FindOwnerAsync(TerraScaleClient sdk, string input, CancellationToken cancellationToken) =>
        input.Length == 0
            ? new ConsoleInvalid("Owner required", "Enter the email address or the user ID of the account.")
            : await sdk.Auth.FindAccountsAsync([input], cancellationToken) switch
            {
                IReadOnlyList<UserInfo> { Count: > 0 } accounts => accounts[0],
                IReadOnlyList<UserInfo> => new ConsoleInvalid(
                    "No account found",
                    input.Contains('@', StringComparison.Ordinal)
                        ? $"No account uses the email address {input}. Check the spelling, or enter the user ID."
                        : $"No account has the user ID {input}. Check it, or enter the email address."),
                ApiFailure failure => failure,
            };

    private static IReadOnlyList<AdminGate> Merge(IReadOnlyList<FeatureGate> items, bool functions) =>
        [.. (functions ? PlatformGates.WithFunctions : PlatformGates.All).Select(definition => items.FirstOrDefault(item => string.Equals(item.Key, definition.Key, StringComparison.Ordinal)) switch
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

        }

        if (operation == "override")
        {
            return await FindOwnerAsync(scope.Client, form["tenantId"], cancellationToken) switch
            {
                UserInfo owner => Naming(
                    await FeatureGatesViewModel.ChangeAsync(scope.Client, platformProjectId, form.With("tenantId", owner.Id), cancellationToken),
                    definition,
                    owner),
                ConsoleInvalid invalid => invalid,
                ApiFailure failure => new ConsoleApiFailed(failure),
            };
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

        return operation is "default" or "inherit"
            ? await FeatureGatesViewModel.ChangeAsync(scope.Client, platformProjectId, form, cancellationToken)
            : new ConsoleInvalid("Unknown change", "Reload the admin page and try again.");
    }

    internal static async ValueTask<ConsoleCommandOutcome> ChangeProjectPlanAsync(
        DashboardTabScope scope,
        string platformProjectId,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        await AuthorizeAsync(scope, platformProjectId, cancellationToken) switch
        {
            AdminOwner => await ChangeProjectPlanOwnerAsync(scope, platformProjectId, form, cancellationToken),
            AdminDenied => new ConsoleInvalid("Owner access required", "Only the verified platform owner can assign project plans."),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };

    private static async ValueTask<ConsoleCommandOutcome> ChangeProjectPlanOwnerAsync(
        DashboardTabScope scope,
        string platformProjectId,
        DashboardForm form,
        CancellationToken cancellationToken)
    {
        var projectId = form["projectId"];
        if (projectId.Length == 0 || projectId.Length > OwnerIdMaxLength)
        {
            return new ConsoleInvalid("Project required", "Reload the admin page and choose a project from the list.");
        }

        if (string.Equals(projectId, platformProjectId, StringComparison.Ordinal))
        {
            return new ConsoleInvalid("Platform project is unlimited", "The internal terrascale project stays unlimited and cannot be assigned a plan.");
        }

        var planSlug = form["planSlug"];
        var name = form["projectName"] is { Length: > 0 and <= OwnerIdMaxLength } given ? given : projectId;
        if (string.Equals(planSlug, ProjectPlanChoices.Inherit, StringComparison.Ordinal))
        {
            return await scope.Client.Billing.ClearProjectPlanOverrideAsync(projectId, cancellationToken) switch
            {
                ProjectPlanCleared => new ConsoleApplied(
                    null,
                    DashboardTones.Ok,
                    $"{name} now follows its owner's account plan.",
                    "Project plan changed"),
                ApiFailure failure => new ConsoleApiFailed(failure),
            };
        }

        if (!ProjectPlanChoices.IsAssignable(planSlug))
        {
            return new ConsoleInvalid("Choose a valid plan", "Select Same as the account, Free, Hobby, Pro, Enterprise or Platform.");
        }

        return await scope.Client.Billing.SetProjectPlanOverrideAsync(
            projectId,
            new SetProjectPlanRequest(planSlug),
            cancellationToken) switch
        {
            ProjectPlanOverrideInfo saved => new ConsoleApplied(
                null,
                DashboardTones.Ok,
                $"{saved.ProjectName ?? saved.ProjectId} now uses {saved.PlanName} limits with $0 billed.",
                "Project plan changed"),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    internal static async ValueTask<ConsoleCommandOutcome> SuspendAppAsync(
        DashboardTabScope scope,
        string platformProjectId,
        DashboardOptions options,
        DashboardForm form,
        IHttpClientFactory? httpFactory,
        CancellationToken cancellationToken) =>
        await AuthorizeAsync(scope, platformProjectId, cancellationToken) switch
        {
            AdminOwner => await AdminSuspensionsViewModel.SuspendAsync(scope, options, form, httpFactory, cancellationToken),
            AdminDenied => new ConsoleInvalid("Owner access required", "Only the verified platform owner can suspend apps."),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };

    internal static async ValueTask<ConsoleCommandOutcome> ResumeAppAsync(
        DashboardTabScope scope,
        string platformProjectId,
        DashboardOptions options,
        DashboardForm form,
        IHttpClientFactory? httpFactory,
        CancellationToken cancellationToken) =>
        await AuthorizeAsync(scope, platformProjectId, cancellationToken) switch
        {
            AdminOwner => await AdminSuspensionsViewModel.ResumeAsync(scope, options, form, httpFactory, cancellationToken),
            AdminDenied => new ConsoleInvalid("Owner access required", "Only the verified platform owner can resume apps."),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };

    private static ConsoleCommandOutcome Naming(ConsoleCommandOutcome outcome, PlatformGateDefinition gate, UserInfo owner) =>
        outcome switch
        {
            ConsoleApplied applied => applied with
            {
                Message = applied.Message
                    .Replace(owner.Id, AdminTabModel.Label(owner), StringComparison.Ordinal)
                    .Replace($"{gate.Key} is ", $"{gate.Label} is ", StringComparison.Ordinal),
            },
            ConsoleRevealed revealed => revealed,
            ConsoleInvalid invalid => invalid,
            ConsoleApiFailed failed => failed,
            ConsoleRedirected redirected => redirected,
        };
}
