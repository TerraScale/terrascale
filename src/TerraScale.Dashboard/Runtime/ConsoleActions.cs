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

    public static string Submit(string url) => $"@post({DashboardJson.JsString(url)}, {{contentType: 'form', requestCancellation: 'disabled', retryMaxCount: 0}})";

    public static string ConfirmSubmit(string url, string question, string title = "Are you sure?", string label = "Confirm", bool danger = true, string? target = null, string? typed = null, string? busyLabel = null, string? targetKind = null) =>
        DashboardConfirm.Guard(Submit(url), title, question, label, danger, target, typed, busyLabel, targetKind);

    public static string ConfirmSubmitDynamic(string url, string messageExpression, string title, string label = "Confirm", bool danger = false, string? targetExpression = null, string? busyLabel = null, string? targetKind = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        ArgumentException.ThrowIfNullOrWhiteSpace(messageExpression);
        const string target = "form => JSON.stringify([form.getAttribute('action'), form.getAttribute('data-on:submit__prevent'), ...Array.from(form.querySelectorAll('input[type=hidden]:not([name=confirmName])'), input => [input.name, input.value])])";
        return $"(el.__tsConfirmed ? (el.__tsConfirmed = false, {Submit(url)}) : "
            + $"(el.closest('dialog.action-dialog')?.close('submitted'), window.__tsPending = {{ form: el, submitter: evt.submitter || null, opener: document.activeElement && document.activeElement !== document.body ? document.activeElement : null, target: ({target})(el) }}, "
            + $"{DashboardConfirm.Fill(DashboardJson.JsString(title), messageExpression, label, danger, targetExpression ?? "''", null, busyLabel, targetKind)}))";
    }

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
        trigger is not null
            ? $"Refreshed {DashboardFormat.Time(renderedAt)}"
            : $"Updated {DashboardFormat.Time(renderedAt)}";
}
