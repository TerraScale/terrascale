namespace TerraScale.Dashboard.Pages.Projects.Models;

public sealed record StarterSeedReport(string Database, int Customers, int Orders, int Events, IReadOnlyList<string> Created);

public readonly record struct StarterSeedFailed(string Step, ApiFailure Failure);

public readonly union StarterSeedOutcome(StarterSeedReport, StarterSeedFailed);
