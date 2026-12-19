using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Setup.Models;

public sealed record SetupCheckoutInput(string PlanSlug, string? RequestHost, string? Provider = null);

public sealed record SetupProjectInput(string Name, string? Plan, string? Checkout = null);

public sealed record SetupDatabaseInput(string Name, IReadOnlyList<string> Regions, string? Plan, string? Checkout = null);

public readonly record struct SetupRedirected(string Url, string? ProjectId = null);

public readonly record struct SetupInvalid(string Title, string Message);

public readonly record struct SetupUnavailable(string Title, string Message);

public readonly record struct SetupFailed(DashboardError Error);

public readonly union SetupCommandOutcome(SetupRedirected, SetupInvalid, SetupUnavailable, SetupFailed);
