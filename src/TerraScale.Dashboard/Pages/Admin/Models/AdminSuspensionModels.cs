namespace TerraScale.Dashboard.Pages.Admin.Models;

public sealed record AdminAppSuspension(
    string Id,
    string ProjectId,
    string Scope,
    string? AppName,
    string Reason,
    string SuspendedBy,
    DateTimeOffset SuspendedAt);

public sealed record AdminAppSuspensionList(IReadOnlyList<AdminAppSuspension> Items);

public sealed record AdminSuspendRequest(string Reason);

public sealed record AdminSuspensionApiError(string? Code, string? Message);
