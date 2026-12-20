using Microsoft.AspNetCore.Components;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Runtime;

public sealed record DashboardTabScope(DashboardUser User, TerraScaleClient Client, DashboardTab Tab, string? ProjectId)
{
    public ProjectInfo? InitialProject { get; init; }

    internal Pages.Shell.Models.ShellState? InitialShell { get; init; }

    public string RequireProjectId => ProjectId ?? string.Empty;

    private string MainSelector =>
        $"{DashboardTabs.MainSelector}[data-tab='{Tab.Key}'][data-project='{Uri.EscapeDataString(RequireProjectId)}']";

    private string TabSelector => $"{MainSelector} {DashboardTabs.TargetSelector}";

    public ValueTask PatchTabAsync<TComponent>(
        DatastarWriter writer,
        IReadOnlyDictionary<string, object?> parameters,
        CancellationToken cancellationToken)
        where TComponent : IComponent
    {
        ArgumentNullException.ThrowIfNull(writer);
        return writer.PatchComponentAsync<TComponent>(parameters, TabSelector, DatastarPatchMode.Inner, cancellationToken);
    }

    public ValueTask RepointStreamAsync(DatastarWriter writer, string? streamUrl, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(writer);
        return writer.PatchComponentAsync<LiveLink>(
            DashboardResponses.Parameters(
                (nameof(LiveLink.Id), DashboardTabs.LinkId),
                (nameof(LiveLink.StreamUrl), streamUrl),
                (nameof(LiveLink.LoadingSignal), DashboardTabs.LoadingSignal),
                (nameof(LiveLink.FailedSignal), DashboardTabs.FailedSignal)),
            $"{MainSelector} {DashboardTabs.LinkSelector}",
            DatastarPatchMode.Outer,
            cancellationToken);
    }

    public ValueTask ReplaceUrlAsync(DatastarWriter writer, string url, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        return writer.ExecuteScriptAsync(
            $"(() => {{ const main = document.querySelector({DashboardJson.JsString(MainSelector)}); if (main && !main.hidden) history.replaceState(null, '', {DashboardJson.JsString(url)}); }})();",
            autoRemove: true,
            cancellationToken);
    }

    public ValueTask ResetFormAsync(DatastarWriter writer, string formId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(writer);
        var scopeSelector = Tab.ProjectScoped
            ? TabSelector
            : $"{DashboardTabs.MainSelector}[data-tab='{Tab.Key}'] {DashboardTabs.TargetSelector}";
        var selector = DashboardJson.JsString($"{scopeSelector} #{formId}");
        return writer.ExecuteScriptAsync(
            $"(() => {{ const el = document.querySelector({selector}); if (!el) return; "
            + "const dialog = el.matches('dialog.ts-slideover') ? el : el.closest('dialog.ts-slideover'); "
            + "const form = el.matches('form') ? el : el.querySelector('form'); "
            + "if (dialog?.open) dialog.close(); form?.reset(); })();",
            autoRemove: true,
            cancellationToken);
    }
}

public readonly record struct DashboardUnknownTab(string Key);

public readonly record struct DashboardProjectUnavailable;

public readonly union DashboardTabScopeOutcome(DashboardTabScope, DashboardProjectUnavailable, DashboardAnonymous, DashboardUnavailable, DashboardUnknownTab);

public sealed class DashboardTabScopes(DashboardSession session, DashboardSdkFactory sdk)
{
    public const string ProjectQuery = DashboardTabs.ProjectQuery;

    public bool IsPlatformProject(string? projectId) =>
        string.Equals(projectId?.Trim(), sdk.Options.PlatformProjectId, StringComparison.Ordinal);

    public async ValueTask<DashboardTabScopeOutcome> ResolveAsync(HttpContext context, string tabKey, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (DashboardTabs.Find(tabKey) is not { } tab)
        {
            return new DashboardUnknownTab(tabKey);
        }

        var projectId = ProjectIdOf(context);
        var outcome = await session.ResolveAsync(context, cancellationToken);
        return outcome switch
        {
            DashboardUser user when !user.Products.Allows(tab.Key) => new DashboardProjectUnavailable(),
            DashboardUser user when tab.Key == DashboardTabs.AdminKey || IsPlatformProject(projectId) => await ResolvePlatformAsync(context, user, tab, cancellationToken),
            DashboardUser user => new DashboardTabScope(user, sdk.ForToken(context, user.Token), tab, projectId),
            DashboardAnonymous anonymous => anonymous,
            DashboardUnavailable unavailable => unavailable,
        };
    }

    private async ValueTask<DashboardTabScopeOutcome> ResolvePlatformAsync(
        HttpContext context,
        DashboardUser user,
        DashboardTab tab,
        CancellationToken cancellationToken)
    {
        var client = sdk.ForToken(context, user.Token);
        var projectId = sdk.Options.PlatformProjectId;
        return await client.Projects.GetProjectAsync(projectId, cancellationToken) switch
        {
            ProjectInfo { IsPlatform: true, Role: ProjectRoles.Owner } project when project.OwnerId == user.Id =>
                new DashboardTabScope(user, client, tab, projectId) { InitialProject = project },
            ProjectInfo => new DashboardProjectUnavailable(),
            ApiFailure failure when failure is NotFound or Forbidden => new DashboardProjectUnavailable(),
            ApiFailure failure => new DashboardUnavailable(failure),
        };
    }

    public async ValueTask<DatastarResponse> RespondAsync(
        HttpContext context,
        string tabKey,
        Func<DashboardTabScope, ValueTask<DatastarResponse>> onScope,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(onScope);
        var outcome = await ResolveAsync(context, tabKey, cancellationToken);
        return outcome switch
        {
            DashboardTabScope scope => await onScope(scope),
            DashboardProjectUnavailable => DatastarResults.Status(StatusCodes.Status404NotFound, "Project not found."),
            DashboardAnonymous anonymous => DashboardResponses.SignInRedirect(PageUrlOf(context, tabKey, ProjectIdOf(context)), anonymous.SessionEnded),
            DashboardUnavailable unavailable => DashboardResponses.Unavailable(unavailable).Then(DashboardResponses.TabLoadedAsync),
            DashboardUnknownTab unknown => DashboardResponses.Toast(DashboardTones.Warn, $"'{unknown.Key}' is not a console view.", "Unknown view").Then(DashboardResponses.TabLoadedAsync),
        };
    }

    public ValueTask<DatastarResponse> RespondStreamAsync(
        HttpContext context,
        string tabKey,
        Func<DashboardTabScope, ValueTask<DatastarResponse>> onScope,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(onScope);
        return RespondFeedAsync(context, tabKey, scope => AuthorizeStreamAsync(context, scope, onScope, cancellationToken), cancellationToken);
    }

    public async ValueTask<DatastarResponse> RespondFeedAsync(
        HttpContext context,
        string tabKey,
        Func<DashboardTabScope, ValueTask<DatastarResponse>> onScope,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(onScope);
        var outcome = await ResolveAsync(context, tabKey, cancellationToken);
        var pageUrl = PageUrlOf(context, tabKey, ProjectIdOf(context));
        return outcome switch
        {
            DashboardTabScope scope => await onScope(scope),
            DashboardProjectUnavailable => DatastarResults.Status(StatusCodes.Status404NotFound, "Project not found."),
            DashboardAnonymous anonymous => DashboardResponses.SignInRedirect(pageUrl, anonymous.SessionEnded),
            DashboardUnavailable unavailable => TabFailed(DashboardErrorMapper.Map(unavailable.Failure), pageUrl),
            DashboardUnknownTab unknown => DashboardResponses.Toast(DashboardTones.Warn, $"'{unknown.Key}' is not a console view.", "Unknown view").Then(DashboardResponses.TabLoadedAsync),
        };
    }

    private static async ValueTask<DatastarResponse> AuthorizeStreamAsync(
        HttpContext context,
        DashboardTabScope scope,
        Func<DashboardTabScope, ValueTask<DatastarResponse>> onScope,
        CancellationToken cancellationToken)
    {
        if (scope.InitialProject is not null || scope.ProjectId is not { Length: > 0 } projectId)
        {
            return await onScope(scope);
        }

        var found = await scope.Client.Projects.GetProjectAsync(projectId, cancellationToken);
        return found switch
        {
            ProjectInfo project => await onScope(scope with { InitialProject = project }),
            ApiFailure failure when !scope.Tab.ProjectScoped && DashboardUrls.Query(context, ProjectQuery).Length == 0 && failure is NotFound or Forbidden => await onScope(scope with { ProjectId = null }),
            ApiFailure failure when failure is NotFound or Forbidden => DatastarResults.Status(StatusCodes.Status404NotFound, "Project not found."),
            ApiFailure failure => TabFailed(DashboardErrorMapper.Map(failure), PageUrlOf(context, scope.Tab.Key, projectId)),
        };
    }

    private static string PageUrlOf(HttpContext context, string tabKey, string? projectId)
    {
        var url = DashboardTabs.PageUrl(tabKey, projectId);
        foreach (var (key, values) in context.Request.Query)
        {
            if (string.Equals(key, ProjectQuery, StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, DashboardLiveFeed.RenderedQuery, StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, DashboardTabs.ShellQuery, StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, DashboardTabs.NavigateQuery, StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, "datastar", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var value in values)
            {
                if (value is { Length: > 0 })
                {
                    url = DashboardUrls.Append(url, key, value);
                }
            }
        }

        return url;
    }

    private static DatastarResponse TabFailed(DashboardError error, string retryUrl) =>
        DatastarResults.Stream((writer, cancellationToken) => DashboardResponses.TabFailedAsync(writer, error, retryUrl, stopStream: true, cancellationToken));

    public static string? ProjectIdOf(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var requested = DashboardUrls.Query(context, ProjectQuery);
        return requested.Length > 0 ? requested : DashboardCookies.Read(context, DashboardCookies.Project);
    }
}
