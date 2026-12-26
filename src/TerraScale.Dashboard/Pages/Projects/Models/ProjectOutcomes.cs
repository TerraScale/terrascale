using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Projects.Models;

public sealed record RenameProjectInput(string Target, string Name);

public sealed record DeleteProjectInput(string Target, string ConfirmName);

public readonly record struct ProjectRedirected(string Url, string? SetProjectId, bool ClearProjectCookie, string? Notice = null);

public readonly record struct ProjectSeeded(string ProjectId, StarterSeedReport Report);

public readonly record struct ProjectValidationFailed(string Message);

public readonly record struct ProjectFailed(string? ProjectId, DashboardError Error);

public readonly union ProjectCommandOutcome(ProjectRedirected, ProjectSeeded, ProjectValidationFailed, ProjectFailed);
