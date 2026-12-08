using System.Text;
using TerraScale.Dashboard.Components;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Runtime;

public static class ConsoleActions
{
    public static string Url(string tab, string path, string? projectId, params ReadOnlySpan<(string Name, string? Value)> query)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tab);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var builder = new StringBuilder("/app/_/").Append(tab).Append('/').Append(path);
        var separator = '?';
        if (projectId is { Length: > 0 })
        {
            builder.Append(separator).Append(DashboardTabScopes.ProjectQuery).Append('=').Append(Uri.EscapeDataString(projectId));
            separator = '&';
        }

        foreach (var (name, value) in query)
        {
            if (value is { Length: > 0 })
            {
                builder.Append(separator).Append(name).Append('=').Append(Uri.EscapeDataString(value));
                separator = '&';
            }
        }

        return builder.ToString();
    }

    public const string RefreshQuery = "refresh";

    public static string Submit(string url)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        var refresh = $"{(url.Contains('?', StringComparison.Ordinal) ? '&' : '?')}{RefreshQuery}=1";
        return $"@post({DashboardJson.JsString(url)} + (${DashboardTabs.LiveSignal} ? '' : {DashboardJson.JsString(refresh)}), {{contentType: 'form', requestCancellation: 'disabled'}})";
    }

    public static bool WantsRefresh(HttpContext context) => DashboardUrls.Query(context, RefreshQuery).Length > 0;

    public static string ConfirmSubmit(string url, string question, string title = "Are you sure?", string label = "Confirm", bool danger = true) =>
        DashboardConfirm.Guard(Submit(url), title, question, label, danger);

    public static string Get(string url) => $"@get({DashboardJson.JsString(url)})";

    public static IReadOnlyList<string> FormValues(HttpContext context, string name)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!context.Request.HasFormContentType || !context.Request.Form.TryGetValue(name, out var values))
        {
            return [];
        }

        return [.. values.Select(static value => value?.Trim() ?? string.Empty).Where(static value => value.Length > 0).Distinct(StringComparer.Ordinal)];
    }

    public static ValueTask PatchNoProjectAsync(DatastarWriter writer, DashboardTab tab, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tab);
        return DashboardResponses.PatchTabAsync<EmptyState>(
            writer,
            DashboardResponses.Parameters(
                (nameof(EmptyState.Title), "Select or create a project"),
                (nameof(EmptyState.Message), $"{tab.Label} works on a single project. Pick one in the sidebar or create one from Projects."),
                (nameof(EmptyState.Icon), tab.Icon)),
            cancellationToken);
    }

    public static string LiveLabel(DashboardLiveEvent? trigger, DateTimeOffset renderedAt) =>
        trigger is { } live
            ? $"Refreshed {DashboardFormat.Time(renderedAt)} after {live.Kind}"
            : $"Rendered {DashboardFormat.Time(renderedAt)}";
}
