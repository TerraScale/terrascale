using System.Security.Cryptography;
using System.Text.Json;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Shell.Models;

public sealed record ShellTarget(DashboardTab? Tab, string Path, IQueryCollection Query, string? RedirectUrl = null)
{
    public string ProjectId => Query.TryGetValue(DashboardTabScopes.ProjectQuery, out var values) && values.Count > 0 && values[0] is { } value ? value : string.Empty;
}

public sealed record ShellState(
    IReadOnlyList<ProjectInfo> Projects,
    DashboardError? ProjectsError,
    AccountSummary? Summary,
    ProjectInfo? ActiveProject)
{
    public bool PlatformOwner { get; init; }

    public bool SetupOpen { get; init; }

    public EarlyCredentials Early { get; init; }

    public IReadOnlyList<EndedKey> EndedKeys { get; init; } = [];

    internal string VersionFor(DashboardUser user)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(new
        {
            user.Info,
            user.Products,
            Projects,
            ProjectId = ActiveProject?.Id,
            Summary,
            PlatformOwner,
        }, DashboardJson.Options);
        return Convert.ToHexString(SHA256.HashData(data).AsSpan(0, 16));
    }
}

public sealed record ShellNavigationModel(
    DashboardTab Tab,
    ShellState State,
    string? StreamUrl,
    IReadOnlyDictionary<string, object?> Signals,
    string PageTitle);

public sealed record ShellMessageModel(
    string Heading,
    DashboardError Error,
    string PrimaryUrl,
    string PrimaryLabel);
