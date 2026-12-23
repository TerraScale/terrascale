namespace TerraScale.Dashboard.Pages.Admin.Models;

public sealed record PlatformGateDefinition(
    string Key,
    string Label,
    string Group,
    string Icon,
    string Description,
    bool EnabledWhenMissing,
    bool OwnerRetains = false,
    string? Requires = null)
{
    public bool AllowsOverrides => !string.Equals(Key, PlatformGates.Signups, StringComparison.Ordinal);

    public string MissingLabel => EnabledWhenMissing ? "On until changed" : "Off until enabled";
}

public static class PlatformGates
{
    public const string Signups = "signups";
    public const string Checkout = "checkout";
    public const string Projects = "create-projects";
    public const string Databases = "create-databases";
    public const string Webhooks = "create-webhooks";
    public const string Apps = "apps";
    public const string Containers = "containers";
    public const string Registry = "registry";
    public const string Functions = "functions";

    public static IReadOnlyList<PlatformGateDefinition> All { get; } =
    [
        new(Signups, "Signups", "Accounts", "UserPlus", "New console accounts. Applies to everyone, so it has no owner overrides.", EnabledWhenMissing: true),
        new(Checkout, "Checkout", "Billing", "CreditCard", "Starting paid plan checkout and plan changes.", EnabledWhenMissing: true),
        new(Projects, "Create projects", "Resources", "FolderKanban", "Creating new projects.", EnabledWhenMissing: true, OwnerRetains: true),
        new(Databases, "Create databases", "Resources", "Database", "Creating new databases in a project.", EnabledWhenMissing: true, OwnerRetains: true),
        new(Webhooks, "Create webhooks", "Resources", "Webhook", "Creating new webhook endpoints.", EnabledWhenMissing: true, OwnerRetains: true),
        new(Apps, "Apps", "Hosting", "Layers", "Hosting and deploying apps.", EnabledWhenMissing: false, OwnerRetains: true),
        new(Containers, "Containers", "Hosting", "Server", "Managing container releases and viewing usage.", EnabledWhenMissing: false, OwnerRetains: true),
        new(Registry, "Registry", "Hosting", "Archive", "Pushing and pulling private images. Requires Containers.", EnabledWhenMissing: false, OwnerRetains: true, Requires: Containers),
    ];

    public static IReadOnlyList<PlatformGateDefinition> WithFunctions { get; } =
    [
        .. All,
        new(Functions, "Functions", "Hosting", "Zap", "Writing, deploying and calling functions. The Functions section stays hidden while this is off.", EnabledWhenMissing: false, OwnerRetains: true),
    ];

    public static PlatformGateDefinition? Find(string? key) =>
        WithFunctions.FirstOrDefault(gate => string.Equals(gate.Key, key, StringComparison.Ordinal));

    public static bool EnabledWhenMissing(string key, bool fallback) => Find(key)?.EnabledWhenMissing ?? fallback;

    public static IReadOnlyList<FeatureGate> WithDefaults(IReadOnlyList<FeatureGate> items) =>
        [.. items
            .Concat(All.Where(definition => items.All(item => item.Key != definition.Key)).Select(static definition => new FeatureGate(definition.Key, definition.EnabledWhenMissing, [])))
            .OrderBy(static gate => gate.Key, StringComparer.Ordinal)];
}
