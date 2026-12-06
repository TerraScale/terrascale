using System.Text;
using TerraScale.Dashboard.Components;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Keys;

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

    public static string Submit(string url) => $"@post({DashboardJson.JsString(url)}, {{contentType: 'form', requestCancellation: 'disabled'}})";

    public static string ConfirmSubmit(string url, string question, string title = "Are you sure?", string label = "Confirm", bool danger = true) =>
        DashboardConfirm.Guard(Submit(url), title, question, label, danger);

    public static string Get(string url) => $"@get({DashboardJson.JsString(url)})";

    public static string Post(string url) => $"@post({DashboardJson.JsString(url)}, {{requestCancellation: 'disabled'}})";

    public static IReadOnlyList<string> FormValues(HttpContext context, string name)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!context.Request.HasFormContentType || !context.Request.Form.TryGetValue(name, out var values))
        {
            return [];
        }

        return [.. values.Select(static value => value?.Trim() ?? string.Empty).Where(static value => value.Length > 0).Distinct(StringComparer.Ordinal)];
    }

    public static ValueTask<DatastarResponse> WithProject(DashboardTabScope scope, Func<string, ValueTask<DatastarResponse>> onProject)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(onProject);
        return scope.ProjectId is { Length: > 0 } projectId
            ? onProject(projectId)
            : ValueTask.FromResult(DashboardResponses.Toast(DashboardTones.Warn, "Select or create a project from Projects first.", "No project selected"));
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

    public static DatastarResponse Then(DatastarResponse first, string tone, string message, string? title = null)
    {
        ArgumentNullException.ThrowIfNull(first);
        return first.Then((writer, cancellationToken) => DashboardResponses.PatchToastAsync(writer, tone, message, title, cancellationToken));
    }

    public static string LiveLabel(DashboardLiveEvent? trigger, DateTimeOffset renderedAt) =>
        trigger is { } live
            ? $"Refreshed {DashboardFormat.Time(renderedAt)} after {live.Kind}"
            : $"Rendered {DashboardFormat.Time(renderedAt)}";
}
