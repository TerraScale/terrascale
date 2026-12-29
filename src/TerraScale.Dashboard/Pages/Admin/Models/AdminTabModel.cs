using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Admin.Models;

public sealed record AdminGate(PlatformGateDefinition Definition, bool Saved, bool DefaultEnabled, IReadOnlyList<FeatureOverride> Overrides)
{
    public string Key => Definition.Key;

    public bool AtBuiltInDefault => !Saved || (DefaultEnabled == Definition.EnabledWhenMissing && Overrides.Count == 0);

    public FeatureOverride? OverrideFor(string ownerId) =>
        Overrides.FirstOrDefault(item => string.Equals(item.TenantId, ownerId, StringComparison.Ordinal));
}

public sealed record AdminProjectPlanRow(string ProjectId, string Name, string? OwnerId, ProjectPlanOverrideInfo? Override)
{
    public string Choice => Override?.PlanSlug ?? ProjectPlanChoices.Inherit;
}

public sealed record AdminDecision(AdminGate Gate, bool Enabled, string Source, string Tone);

public sealed record AdminTabModel(string ProjectId, string OwnerId, string SelectedKey, string LookupOwner)
{
    public const string Tab = DashboardTabs.AdminKey;
    public const string GateQuery = "gate";
    public const string OwnerQuery = "owner";
    public const string AuditQuery = "audit";
    public const string Action = "gates/change";
    public const string FindOwnerAction = "owners/find";
    public const string ProjectPlanAction = "project-plans/change";
    public const string SuspendAppAction = "apps/suspend";
    public const string ResumeAppAction = "apps/resume";
    public const string OverrideForm = "feature-override";
    public const int AuditCount = 8;
    public const int FullAuditCount = 100;

    public IReadOnlyList<AdminGate> Gates { get; init; } = [];

    public IReadOnlyList<ProjectPlanOverrideInfo> ProjectPlans { get; init; } = [];

    public DashboardError? ProjectPlansError { get; init; }

    public IReadOnlyList<AdminProjectPlanRow> ProjectRows { get; init; } = [];

    public DashboardError? ProjectRowsError { get; init; }

    public IReadOnlyList<AdminAppSuspension> Suspensions { get; init; } = [];

    public DashboardError? SuspensionsError { get; init; }

    public IReadOnlyList<ProjectPlanChoice> PlanChoices { get; init; } = ProjectPlanChoices.From([]);

    public int OtherGateCount { get; init; }

    public DashboardError? Error { get; init; }

    public bool Denied { get; init; }

    public bool ShowAudit { get; init; }

    public string LookupInput { get; init; } = LookupOwner;

    public string? LookupProblem { get; init; }

    public IReadOnlyDictionary<string, UserInfo> Accounts { get; init; } = System.Collections.Frozen.FrozenDictionary<string, UserInfo>.Empty;

    public bool AccountsKnown { get; init; } = true;

    public UserInfo? FoundOwner => AccountOf(LookupOwner);

    public UserInfo? AccountOf(string ownerId) => Accounts.GetValueOrDefault(ownerId);

    public string OwnerLabel(string ownerId) => AccountOf(ownerId) is { } account ? Label(account) : ownerId;

    public static string Label(UserInfo account)
    {
        ArgumentNullException.ThrowIfNull(account);
        return account.Name.Length > 0 && !string.Equals(account.Name, account.Email, StringComparison.OrdinalIgnoreCase)
            ? $"{account.Name} ({account.Email})"
            : account.Email;
    }

    public IReadOnlyList<AuditLogEntry> Audit { get; init; } = [];

    public DashboardError? AuditError { get; init; }

    public AdminGate? Selected => Gates.FirstOrDefault(gate => string.Equals(gate.Key, SelectedKey, StringComparison.Ordinal));

    public int OpenCount => Gates.Count(static gate => gate.DefaultEnabled);

    public int SavedCount => Gates.Count(static gate => !gate.AtBuiltInDefault);

    public int OverrideCount => Gates.Sum(static gate => gate.Overrides.Count);

    public int OverriddenGateCount => Gates.Count(static gate => gate.Overrides.Count > 0);

    public bool RegistryBlocked =>
        Find(PlatformGates.Registry) is { DefaultEnabled: true } && Find(PlatformGates.Containers) is { DefaultEnabled: false };

    public string Filter { get; } = DashboardBusy.Signal("admin-gate-filter", ProjectId, SelectedKey);

    public string OverrideFilter { get; } = DashboardBusy.Signal("admin-override-filter", ProjectId, SelectedKey);

    public string AuditFilter { get; } = DashboardBusy.Signal("admin-audit-filter", ProjectId);

    public string ProjectPlanFilter { get; } = DashboardBusy.Signal("admin-project-plan-filter", ProjectId);

    public string SuspensionsFilter { get; } = DashboardBusy.Signal("admin-app-suspensions-filter", ProjectId);

    public string ChangeUrl => ConsoleActions.Url(Tab, Action, null, (GateQuery, SelectedKey), (OwnerQuery, LookupOwner));

    public string ProjectPlanChangeUrl => ConsoleActions.Url(Tab, ProjectPlanAction, null, (GateQuery, SelectedKey), (OwnerQuery, LookupOwner));

    public string SuspendAppUrl => ConsoleActions.Url(Tab, SuspendAppAction, null, (GateQuery, SelectedKey), (OwnerQuery, LookupOwner));

    public string ResumeAppUrl => ConsoleActions.Url(Tab, ResumeAppAction, null, (GateQuery, SelectedKey), (OwnerQuery, LookupOwner));

    public string AuditUrl => WorkspaceExpressions.WithQuery(DashboardTabs.PageUrl(Tab, null), (AuditQuery, "1"), (OwnerQuery, LookupOwner));

    public AdminGate? Find(string key) => Gates.FirstOrDefault(gate => string.Equals(gate.Key, key, StringComparison.Ordinal));

    public static string Page(string? key = null, string? owner = null) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.PageUrl(Tab, null), (GateQuery, key), (OwnerQuery, owner));

    public static string Navigate(string? key = null, string? owner = null) =>
        DashboardNav.InTab(WorkspaceExpressions.WithQuery(DashboardTabs.FragmentUrl(Tab, null), (GateQuery, key), (OwnerQuery, owner)));

    public string FindOwnerUrl => ConsoleActions.Url(Tab, FindOwnerAction, null, (GateQuery, SelectedKey));

    public string Busy(string action, string? target = null) => DashboardBusy.Signal(Tab, SelectedKey, action, target);

    public static string? AuditOwner(AuditLogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.Metadata is { } metadata && metadata.TryGetValue("tenant_id", out var owner) && owner.Length > 0 ? owner : null;
    }

    public static string ControlId(string prefix, string value) => $"{prefix}-{DashboardBusy.Signal(prefix, value)}";

    public AdminDecision Decide(AdminGate gate, string ownerId)
    {
        var own = Evaluate(gate, ownerId);
        if (gate.Definition.Requires is { } required && Find(required) is { } dependency && own.Enabled && !Evaluate(dependency, ownerId).Enabled)
        {
            return new AdminDecision(gate, false, $"Blocked: {dependency.Definition.Label} is off", DashboardTones.Warn);
        }

        return own;
    }

    private AdminDecision Evaluate(AdminGate gate, string ownerId)
    {
        if (gate.Definition.OwnerRetains && string.Equals(ownerId, OwnerId, StringComparison.Ordinal))
        {
            return new AdminDecision(gate, true, "Platform owner", DashboardTones.Info);
        }

        if (gate.Definition.AllowsOverrides && gate.OverrideFor(ownerId) is { } match)
        {
            return new AdminDecision(gate, match.Enabled, "Owner override", match.Enabled ? DashboardTones.Ok : DashboardTones.Muted);
        }

        return new AdminDecision(gate, gate.DefaultEnabled, gate.Saved ? "Platform default" : "Built-in default", gate.DefaultEnabled ? DashboardTones.Ok : DashboardTones.Muted);
    }

    public static string State(bool enabled) => enabled ? "On" : "Off";
}
