namespace TerraScale.Dashboard.Runtime;

public sealed record ConsoleVariantOption(string Value, string Label, string Description);

public sealed record ConsoleVariantGroup(string Key, string Label, IReadOnlyList<ConsoleVariantOption> Options);

public static class ConsoleVariants
{
    public const string StorageKey = "ts_console_variants";

    public static IReadOnlyList<ConsoleVariantGroup> All { get; } =
    [
        new("nav", "Sidebar", [
            new("a", "Compact", "Section labels, 32px rows, developer links folded into an icon row above your account."),
            new("b", "Hairlines", "No section labels. Groups split by hairlines, developer links listed."),
            new("c", "Accent rail", "Section labels, active page marked by a cobalt rail, developer links in a collapsible group."),
        ]),
        new("picker", "Project switcher", [
            new("a", "Search", "Searchable list with role, check mark on the active project and quick actions."),
            new("b", "Compact", "Short list with names only. No search field."),
            new("c", "Grouped", "Owned and shared groups with role badges and project IDs."),
        ]),
        new("user", "User menu", [
            new("a", "Topbar card", "Avatar in the topbar opens a card with plan, security status and theme."),
            new("b", "Sidebar", "Your name in the sidebar footer opens the menu upward."),
            new("c", "Topbar list", "Avatar in the topbar opens a plain list without the header card."),
        ]),
        new("loading", "Page loading", [
            new("a", "Top bar", "A thin cobalt bar along the top edge. Content stays readable."),
            new("b", "Bar + fade", "The top bar plus a soft fade of the current page while the next one loads."),
            new("c", "Spinner", "A spinner beside the page title and a soft fade. No top bar."),
        ]),
        new("tabs", "Page tabs", [
            new("a", "Underline", "Horizontal tabs with an underline on the active tab."),
            new("b", "Segmented", "Horizontal pill group, active tab raised."),
            new("c", "Side rail", "Vertical tabs to the left of the content on wide screens."),
        ]),
        new("security", "Security methods", [
            new("a", "Stacked", "Password, two-factor and passkeys stacked full width."),
            new("b", "Two columns", "Two-factor and passkeys side by side on wide screens."),
        ]),
        new("plan", "Billing overview", [
            new("a", "Facts row", "Plan facts in one hairline row under the plan name."),
            new("b", "Price hero", "Large monthly price beside the plan name, facts in a grid."),
        ]),
    ];
}
