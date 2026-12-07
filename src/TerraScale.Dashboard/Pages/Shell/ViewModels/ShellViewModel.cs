using System.Globalization;
using Microsoft.AspNetCore.WebUtilities;
using TerraScale.Dashboard.Pages.Shell.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Shell.ViewModels;

public sealed class ShellViewModel(TimeProvider timeProvider)
{
    public ShellNavigationModel BuildNavigation(DashboardTab tab, ShellTarget target, ShellState state)
    {
        ArgumentNullException.ThrowIfNull(tab);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(state);
        var active = state.ActiveProject;
        var needsProject = tab.ProjectScoped && active is null;
        var nonce = timeProvider.GetUtcNow().ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        var streamUrl = needsProject
            ? null
            : DashboardUrls.Append(DashboardTabs.StreamUrl(tab.Key, active?.Id, target.Query), DashboardTabs.NavigationQuery, nonce);
        var signals = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [DashboardTabs.TabSignal] = tab.Key,
            [DashboardTabs.ProjectSignal] = active?.Id ?? string.Empty,
            [DashboardTabs.NavSignal] = false,
            [DashboardTabs.LiveSignal] = false,
            [DashboardLiveFeed.PausedSignal] = false,
        };
        if (needsProject)
        {
            signals[DashboardTabs.LoadingSignal] = false;
        }

        return new ShellNavigationModel(
            tab,
            state,
            streamUrl,
            needsProject,
            signals,
            DashboardJson.JsString(DashboardTabs.Title(tab)));
    }

    public static async ValueTask<ShellState> LoadAsync(
        TerraScaleClient client,
        string requestedProjectId,
        string? rememberedProjectId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        var listedTask = client.Projects.ListAsync(cancellationToken);
        var summaryTask = client.Auth.GetSummaryAsync(cancellationToken);
        await Task.WhenAll(listedTask, summaryTask);
        var (projects, error) = ProjectsOf(await listedTask);
        var summary = SummaryOf(await summaryTask);
        var active = Select(projects, requestedProjectId, rememberedProjectId);
        return new ShellState(projects, error, summary, active);
    }

    public static AccountSummary? SummaryOf(GetAccountSummaryOutcome outcome) => outcome switch
    {
        AccountSummary summary => summary,
        ApiFailure => null,
    };

    public static (IReadOnlyList<ProjectInfo> Projects, DashboardError? Error) ProjectsOf(ListProjectsOutcome outcome) => outcome switch
    {
        IReadOnlyList<ProjectInfo> items => (items, null),
        ApiFailure failure => ([], DashboardErrorMapper.Map(failure)),
    };

    public static ProjectInfo? Select(IReadOnlyList<ProjectInfo> projects, string requested, string? remembered)
    {
        ArgumentNullException.ThrowIfNull(projects);
        return projects.FirstOrDefault(p => string.Equals(p.Id, requested, StringComparison.Ordinal))
            ?? projects.FirstOrDefault(p => string.Equals(p.Id, remembered, StringComparison.Ordinal))
            ?? (projects.Count > 0 ? projects[0] : null);
    }

    public static ShellTarget Parse(string raw)
    {
        var safe = DashboardUrls.SafeNext(raw);
        var hash = safe.IndexOf('#', StringComparison.Ordinal);
        if (hash >= 0)
        {
            safe = safe[..hash];
        }

        var queryStart = safe.IndexOf('?', StringComparison.Ordinal);
        var path = (queryStart >= 0 ? safe[..queryStart] : safe).TrimEnd('/');
        var query = new QueryCollection(QueryHelpers.ParseQuery(queryStart >= 0 ? safe[queryStart..] : string.Empty));
        var tab = string.Equals(path, DashboardUrls.AppHome, StringComparison.Ordinal) || path.Length == 0
            ? DashboardTabs.Default
            : path.StartsWith(DashboardUrls.AppHome + "/", StringComparison.Ordinal) && path.IndexOf('/', DashboardUrls.AppHome.Length + 1) < 0
                ? DashboardTabs.Find(Uri.UnescapeDataString(path[(DashboardUrls.AppHome.Length + 1)..]))
                : null;
        return new ShellTarget(tab, safe, query);
    }

    public static ShellMessageModel SignInMessage(DashboardTab tab, string currentPathAndQuery)
    {
        ArgumentNullException.ThrowIfNull(tab);
        return new ShellMessageModel(
            "Sign in to the TerraScale console",
            $"{tab.Label} needs a signed-in account. Your session may have expired.",
            null,
            DashboardUrls.LoginFor(currentPathAndQuery),
            "Sign in",
            DashboardUrls.WithNext(DashboardUrls.Register, DashboardUrls.SafeNext(currentPathAndQuery)),
            "Create an account");
    }

    public static ShellMessageModel UnavailableMessage(DashboardUnavailable unavailable, DashboardTab tab)
    {
        ArgumentNullException.ThrowIfNull(tab);
        return new ShellMessageModel(
            "Console temporarily unavailable",
            null,
            DashboardErrorMapper.Map(unavailable.Failure),
            DashboardTabs.PageUrl(tab.Key, null),
            "Try again");
    }
}
