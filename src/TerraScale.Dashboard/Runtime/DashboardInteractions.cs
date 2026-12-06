using System.Security.Cryptography;
using System.Text;

namespace TerraScale.Dashboard.Runtime;

public static class DashboardNav
{
    public const string PlainClick = "evt.button === 0 && !evt.metaKey && !evt.ctrlKey && !evt.shiftKey && !evt.altKey";

    public const string Controller = "(window.__tsNav && window.__tsNav.abort(), window.__tsNav = new AbortController())";

    public static readonly string Page =
        $"{PlainClick} && (evt.preventDefault(), ${DashboardTabs.NavSignal} = false, ${DashboardTabs.LoadingSignal} = true, history.pushState(null, '', el.href), {NavigateTo("el.getAttribute('href')")})";

    public static readonly string PopState =
        $"location.pathname.startsWith('/app') && (${DashboardTabs.LoadingSignal} = true, {NavigateTo("location.pathname + location.search")})";

    public static readonly string ProjectChange =
        $"const target = '/app/' + ${DashboardTabs.TabSignal} + '?{DashboardTabScopes.ProjectQuery}=' + encodeURIComponent(el.value); "
        + $"${DashboardTabs.NavSignal} = false; ${DashboardTabs.LoadingSignal} = true; history.pushState(null, '', target); {NavigateTo("target")}";

    public static string InTab(string fragmentUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fragmentUrl);
        return $"{PlainClick} && (evt.preventDefault(), ${DashboardTabs.LoadingSignal} = true, history.pushState(null, '', el.href), @get({DashboardJson.JsString(fragmentUrl)}, {{requestCancellation: {Controller}, retryMaxCount: 2}}))";
    }

    public static string InTabForm(string fragmentRoute)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fragmentRoute);
        return $"${DashboardTabs.LoadingSignal} = true; history.pushState(null, '', el.action + '?' + new URLSearchParams(new FormData(el))); "
            + $"@get({DashboardJson.JsString(fragmentRoute)}, {{contentType: 'form', requestCancellation: {Controller}, retryMaxCount: 2}})";
    }

    public static string NavHref(string tabKey) =>
        $"{DashboardJson.JsString($"/app/{Uri.EscapeDataString(tabKey)}")} + (${DashboardTabs.ProjectSignal} ? '?{DashboardTabScopes.ProjectQuery}=' + encodeURIComponent(${DashboardTabs.ProjectSignal}) : '')";

    public static string IsTab(string tabKey) => $"${DashboardTabs.TabSignal} === {DashboardJson.JsString(tabKey)}";

    private static string NavigateTo(string targetExpression) =>
        $"@get({DashboardJson.JsString($"{DashboardTabs.NavigateRoute}?{DashboardTabs.NavigateQuery}=")} + encodeURIComponent({targetExpression}), {{requestCancellation: {Controller}, retryMaxCount: 2}})";
}

public static class DashboardConfirm
{
    public const string OpenSignal = "_confirmOpen";
    public const string TitleSignal = "_confirmTitle";
    public const string MessageSignal = "_confirmMessage";
    public const string LabelSignal = "_confirmLabel";
    public const string DangerSignal = "_confirmDanger";
    public const string DialogId = "ts-confirm";
    public const string CancelId = "ts-confirm-cancel";

    public static readonly string Accept =
        "const form = window.__tsPendingForm, submitter = window.__tsPendingSubmitter; window.__tsPendingForm = null; window.__tsPendingSubmitter = null; "
        + $"${OpenSignal} = false; "
        + "if (form && form.isConnected) { form.__tsConfirmed = true; form.requestSubmit(submitter && submitter.isConnected && submitter.form === form ? submitter : undefined); }";

    public static readonly string Dismiss =
        $"${OpenSignal} = false; const back = window.__tsPendingSubmitter; window.__tsPendingForm = null; window.__tsPendingSubmitter = null; back && back.isConnected && back.focus()";

    public static readonly string Escape = $"${OpenSignal} && evt.key === 'Escape' && (evt.preventDefault(), {Wrap(Dismiss)})";

    public static readonly string Backdrop = $"evt.target === el && {Wrap(Dismiss)}";

    public static readonly string FocusOnOpen =
        $"${OpenSignal} && requestAnimationFrame(() => document.getElementById({DashboardJson.JsString(CancelId)})?.focus())";

    public const string TrapFocus =
        "evt.key === 'Tab' && (() => { const buttons = [...el.querySelectorAll('button')]; const first = buttons[0], last = buttons[buttons.length - 1]; "
        + "if (evt.shiftKey && document.activeElement === first) { evt.preventDefault(); last.focus(); } "
        + "else if (!evt.shiftKey && document.activeElement === last) { evt.preventDefault(); first.focus(); } })()";

    public static string Guard(string postExpression, string title, string message, string label, bool danger = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(postExpression);
        return $"(el.__tsConfirmed ? (el.__tsConfirmed = false, {postExpression}) : "
            + $"(window.__tsPendingForm = el, window.__tsPendingSubmitter = evt.submitter || null, "
            + $"${TitleSignal} = {DashboardJson.JsString(title)}, ${MessageSignal} = {DashboardJson.JsString(message)}, "
            + $"${LabelSignal} = {DashboardJson.JsString(label)}, ${DangerSignal} = {(danger ? "true" : "false")}, ${OpenSignal} = true))";
    }

    public static IReadOnlyDictionary<string, object?> Signals() =>
        new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [OpenSignal] = false,
            [TitleSignal] = string.Empty,
            [MessageSignal] = string.Empty,
            [LabelSignal] = "Confirm",
            [DangerSignal] = true,
        };

    private static string Wrap(string statements) => $"(() => {{ {statements}; }})()";
}

public static class DashboardBusy
{
    public static string Signal(params ReadOnlySpan<string?> parts)
    {
        var builder = new StringBuilder();
        foreach (var part in parts)
        {
            builder.Append(part).Append('\u001f');
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
        return "_busy" + Convert.ToHexStringLower(hash.AsSpan(0, 6));
    }
}

public static class DashboardFilter
{
    public static string Show(string signal)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(signal);
        return $"!${signal} || (el.dataset.filterText || '').includes(${signal}.trim().toLowerCase())";
    }

    public static string NoMatches(string signal, string tableId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(signal);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableId);
        return $"${signal}.trim().length > 0 && ![...document.querySelectorAll({DashboardJson.JsString($"#{tableId} tbody tr")})].some(row => (row.dataset.filterText || '').includes(${signal}.trim().toLowerCase()))";
    }

    public static string Text(params ReadOnlySpan<string?> values)
    {
        var builder = new StringBuilder();
        foreach (var value in values)
        {
            if (value is { Length: > 0 })
            {
                builder.Append(value.ToLowerInvariant()).Append(' ');
            }
        }

        return builder.ToString().TrimEnd();
    }
}
