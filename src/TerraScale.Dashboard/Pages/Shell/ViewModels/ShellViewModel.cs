using System.Globalization;
using Microsoft.AspNetCore.WebUtilities;
using TerraScale.Dashboard.Pages.Setup.ViewModels;
using TerraScale.Dashboard.Pages.Shell.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Shell.ViewModels;

public sealed class ShellViewModel(TimeProvider timeProvider)
{
    public const string LegacyConnectKey = "connect";

    public ShellNavigationModel BuildNavigation(DashboardTab tab, ShellTarget target, ShellState state)
    {
        ArgumentNullException.ThrowIfNull(tab);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(state);
        var active = state.ActiveProject;
        var needsProject = (tab.ProjectScoped || tab.Key == DashboardTabs.DefaultKey) && active is null;
        var nonce = timeProvider.GetUtcNow().ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        var streamUrl = needsProject
            ? null
            : DashboardUrls.Append(DashboardTabs.FeedUrl(tab, active?.Id, target.Query), DashboardTabs.NavigationQuery, nonce);
        var signals = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [DashboardTabs.TabSignal] = tab.Key,
            [DashboardTabs.ProjectSignal] = active?.Id ?? string.Empty,
            [DashboardTabs.ProjectCountSignal] = state.Projects.Count,
            [DashboardTabs.SetupSignal] = state.SetupOpen,
            [DashboardTabs.NavSignal] = false,
            [DashboardTabs.LiveSignal] = false,
            [DashboardLiveFeed.PausedSignal] = false,
            [DashboardTabs.FailedSignal] = false,
            [DashboardTabs.LoadingSignal] = !needsProject,
        };

        return new ShellNavigationModel(
            tab,
            state,
            streamUrl,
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
        var listedTask = PagedListing.ProjectsAsync(client, cancellationToken);
        var summaryTask = client.Auth.GetSummaryAsync(cancellationToken);
        await Task.WhenAll(listedTask, summaryTask);
        var listed = await listedTask;
        var (projects, error) = ProjectsOf(listed);
        var summary = SummaryOf(await summaryTask);
        var active = Select(projects, requestedProjectId, rememberedProjectId);
        return new ShellState(projects, error, summary, active) { PlatformOwner = OwnsPlatform(listed) };
    }

    public static async ValueTask<ShellState> WithFirstStepsAsync(
        HttpContext context,
        TerraScaleClient client,
        DashboardUser user,
        ShellState state,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(state);
        if (state.ProjectsError is not null)
        {
            return state;
        }

        ProjectInfo[] owned = [.. state.Projects.Where(project => !project.IsPlatform && string.Equals(project.OwnerId, user.Id, StringComparison.Ordinal))];
        var early = user.Info.EmailVerified
            ? Task.FromResult(EarlyCredentials.None)
            : EarlyCredentialMemory.FindAsync(context, client, user, owned, cancellationToken);
        var open = owned is [{ IsPersonal: true } only]
            ? LacksDatabaseAsync(client, only.Id, cancellationToken)
            : Task.FromResult(state.Projects.Count == 0);
        var ended = EndedKeys.ByVerificationAsync(context, client, user, state.Projects, now, cancellationToken);
        await Task.WhenAll(early, open, ended);
        return state with { Early = await early, SetupOpen = await open, EndedKeys = await ended };
    }

    private static async Task<bool> LacksDatabaseAsync(TerraScaleClient client, string projectId, CancellationToken cancellationToken) =>
        await client.Projects.ListDatabasesAsync(projectId, cancellationToken) switch
        {
            IReadOnlyList<DatabaseInfo> databases => SetupViewModel.PickDatabase(databases, null) is null,
            ApiFailure => false,
        };

    public static AccountSummary? SummaryOf(GetAccountSummaryOutcome outcome) => outcome switch
    {
        AccountSummary summary => summary,
        ApiFailure => null,
    };

    public static (IReadOnlyList<ProjectInfo> Projects, DashboardError? Error) ProjectsOf(PagedListingOutcome<ProjectInfo> outcome) => outcome switch
    {
        IReadOnlyList<ProjectInfo> items => ([.. items.Where(static project => !project.IsPlatform || project.Role == ProjectRoles.Owner)], null),
        ApiFailure failure => ([], DashboardErrorMapper.Map(failure)),
    };

    public static bool OwnsPlatform(PagedListingOutcome<ProjectInfo> outcome) => outcome switch
    {
        IReadOnlyList<ProjectInfo> items => items.Any(static project => project.IsPlatform && project.Role == ProjectRoles.Owner),
        ApiFailure => false,
    };

    public static ProjectInfo? Select(IReadOnlyList<ProjectInfo> projects, string requested, string? remembered)
    {
        ArgumentNullException.ThrowIfNull(projects);
        if (requested is { Length: > 0 })
        {
            return projects.FirstOrDefault(p => string.Equals(p.Id, requested, StringComparison.Ordinal));
        }

        return projects.FirstOrDefault(p => string.Equals(p.Id, remembered, StringComparison.Ordinal))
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
        if (string.Equals(path, DashboardUrls.AppHome, StringComparison.Ordinal) || path.Length == 0)
        {
            return new ShellTarget(DashboardTabs.Default, safe, query);
        }

        if (path.StartsWith(DashboardUrls.AppHome + "/", StringComparison.Ordinal) && path.IndexOf('/', DashboardUrls.AppHome.Length + 1) < 0)
        {
            var segment = Uri.UnescapeDataString(path[(DashboardUrls.AppHome.Length + 1)..]);
            if (string.Equals(segment, LegacyConnectKey, StringComparison.OrdinalIgnoreCase))
            {
                var projectId = query.TryGetValue(DashboardTabScopes.ProjectQuery, out var values) && values.Count > 0 ? values[0] : null;
                return new ShellTarget(null, safe, query, DashboardTabs.PageUrl(DashboardTabs.DefaultKey, projectId) + DashboardTabs.ConnectAnchor);
            }

            return new ShellTarget(DashboardTabs.Find(segment), safe, query);
        }

        return new ShellTarget(null, safe, query);
    }

    public static ShellMessageModel UnavailableMessage(DashboardUnavailable unavailable, string retryUrl)
    {
        return new ShellMessageModel(
            "Console temporarily unavailable",
            DashboardErrorMapper.Map(unavailable.Failure),
            retryUrl,
            "Try again");
    }
}
