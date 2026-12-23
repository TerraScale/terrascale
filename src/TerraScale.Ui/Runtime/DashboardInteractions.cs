using System.Security.Cryptography;
using System.Text;

namespace TerraScale.Ui.Runtime;

public static class DashboardNav
{
    public const string PlainClick = "evt.button === 0 && !evt.metaKey && !evt.ctrlKey && !evt.shiftKey && !evt.altKey";

    public const string Controller = "(window.__tsNav && window.__tsNav.abort(), window.__tsNav = new AbortController())";

    private static readonly string StartLoading = $"${DashboardTabs.LoadingSignal} = true, ${DashboardTabs.RefineSignal} = false, window.__tsRefocus = null";

    private static readonly string StartRefining = $"${DashboardTabs.LoadingSignal} = true, ${DashboardTabs.RefineSignal} = true";

    private static readonly string AlreadyShown =
        $"!${DashboardTabs.FailedSignal} && (el.href === location.href || !${DashboardTabs.LoadingSignal} && el.classList.contains('is-active'))";

    private const string SelectOption =
        "(() => { const group = el.closest('[role=group]'); window.__tsRefocus = { href: el.getAttribute('href'), group: group?.getAttribute('aria-label') ?? null, text: el.textContent.trim() }; "
        + "if (!group) return; const current = group.querySelector('[aria-current]')?.getAttribute('aria-current') || 'page'; "
        + "group.querySelectorAll('.ts-segmented-item').forEach(item => { const on = item === el; item.classList.toggle('is-active', on); on ? item.setAttribute('aria-current', current) : item.removeAttribute('aria-current'); }); })()";

    public const string RestoreFocus =
        "(() => { const want = window.__tsRefocus; window.__tsRefocus = null; const active = document.activeElement; "
        + "if (!want || active && active !== document.body && active.isConnected) return; "
        + "const links = [...el.querySelectorAll('a.ts-segmented-item[href]')]; "
        + "(links.find(a => a.getAttribute('href') === want.href) || links.find(a => a.closest('[role=group]')?.getAttribute('aria-label') === want.group && a.textContent.trim() === want.text))?.focus({ preventScroll: true }); })()";

    public static readonly string Page =
        $"{PlainClick} && (evt.preventDefault(), ${DashboardTabs.NavSignal} = false, {StartLoading}, history.pushState(null, '', el.href), {NavigateTo("el.getAttribute('href')")})";

    public static readonly string Refine =
        $"{PlainClick} && (evt.preventDefault(), {AlreadyShown} || ({StartRefining}, {SelectOption}, history.pushState(null, '', el.href), {NavigateTo("el.getAttribute('href')", refine: true)}))";

    public static readonly string SelectedPage =
        $"const target = el.selectedOptions[0].dataset.url; {StartLoading}; history.pushState(null, '', target); {NavigateTo("target")}";

    public static readonly string PopState =
        $"location.pathname.startsWith('/app') && ({StartLoading}, {NavigateTo("location.pathname + location.search")})";

    public static readonly string Retry =
        $"{StartLoading}, {NavigateTo("location.pathname + location.search")}";

    public static readonly string Inert = $"${DashboardTabs.LoadingSignal} && !${DashboardTabs.RefineSignal}";

    public static string InTab(string fragmentUrl, bool refine = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fragmentUrl);
        var fetch = $"history.pushState(null, '', el.href), {Begin("el.href", refine ? "refine" : "section")}, @get({DashboardJson.JsString(fragmentUrl)}, {{requestCancellation: {Controller}, retryMaxCount: 2}})";
        return refine
            ? $"{PlainClick} && (evt.preventDefault(), {AlreadyShown} || ({StartRefining}, {SelectOption}, {fetch}))"
            : $"{PlainClick} && (evt.preventDefault(), {StartLoading}, {fetch})";
    }

    public static string InTabForm(string fragmentRoute, string hash = "")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fragmentRoute);
        return $"{StartLoading}; history.pushState(null, '', el.getAttribute('action') + '?' + new URLSearchParams(new FormData(el)) + {DashboardJson.JsString(hash)}); "
            + $"{Begin("location.href", "refine")}; @get({DashboardJson.JsString(fragmentRoute)}, {{contentType: 'form', requestCancellation: {Controller}, retryMaxCount: 2}})";
    }

    public static string NavHref(string tabKey) =>
        $"{DashboardJson.JsString($"/app/{Uri.EscapeDataString(tabKey)}")} + (${DashboardTabs.ProjectSignal} ? '?{DashboardTabs.ProjectQuery}=' + encodeURIComponent(${DashboardTabs.ProjectSignal}) : '')";

    public static string SectionHref(string tabKey, string section) =>
        $"{DashboardJson.JsString($"/app/{Uri.EscapeDataString(tabKey)}?{DashboardAuthSections.Query}={Uri.EscapeDataString(section)}")} + (${DashboardTabs.ProjectSignal} ? '&{DashboardTabs.ProjectQuery}=' + encodeURIComponent(${DashboardTabs.ProjectSignal}) : '')";

    public static string IsTab(string tabKey) => $"${DashboardTabs.TabSignal} === {DashboardJson.JsString(tabKey)}";

    private static string Begin(string targetExpression, string kind) =>
        $"${DashboardTabs.TabSignal} = window.tsNavigation?.start(el, {targetExpression}, '{kind}') ?? ${DashboardTabs.TabSignal}";

    private static string NavigateTo(string targetExpression, bool refine = false) =>
        $"{Begin(targetExpression, refine ? "refine" : "page")}, @get({DashboardJson.JsString($"{DashboardTabs.NavigateRoute}?{DashboardTabs.NavigateQuery}=")} + encodeURIComponent({targetExpression}) + '&{DashboardTabs.ShellQuery}=' + (document.querySelector('#ts-main:not([hidden])')?.dataset.shell || ''), {{requestCancellation: {Controller}, retryMaxCount: 2}})";
}

public static class DashboardConfirm
{
    public const string OpenSignal = "_confirmOpen";
    public const string TitleSignal = "_confirmTitle";
    public const string MessageSignal = "_confirmMessage";
    public const string LabelSignal = "_confirmLabel";
    public const string DangerSignal = "_confirmDanger";
    public const string TargetSignal = "_confirmTarget";
    public const string TargetKindSignal = "_confirmTargetKind";
    public const string TypedSignal = "_confirmTyped";
    public const string EntrySignal = "_confirmEntry";
    public const string BusySignal = "_confirmBusy";
    public const string BusyLabelSignal = "_confirmBusyLabel";
    public const string ErrorSignal = "_confirmError";
    public const string DialogId = "ts-confirm";
    public const string CancelId = "ts-confirm-cancel";
    public const string InputId = "ts-confirm-input";
    public const string TypedPlaceholder = "Type the name";
    public const string NameField = "confirmName";

    private const string Target = "form => JSON.stringify([form.getAttribute('action'), form.getAttribute('data-on:submit__prevent'), ...Array.from(form.querySelectorAll('input[type=hidden]:not([name=confirmName])'), input => [input.name, input.value])])";

    private const string FailedMessage = "Request failed. Check your connection and try again.";

    private const string ChangedMessage = "This item changed while the confirmation was open. Nothing was changed. Cancel and try again.";

    public static readonly string Blocked = $"${BusySignal} || ${TypedSignal} !== '' && ${EntrySignal}.trim() !== ${TypedSignal}";

    private static readonly string RestoreFocus =
        "const back = [pending?.submitter, pending?.opener].find(item => item && item.isConnected && item.getClientRects().length); "
        + $"requestAnimationFrame(() => (back && back.isConnected && back.getClientRects().length ? back : window.tsFocusSettle ? null : document.getElementById({DashboardJson.JsString(DashboardTabs.MainId)}))?.focus())";

    private static readonly string Close = $"${OpenSignal} = false; ${BusySignal} = false; window.__tsConfirmForm = null; window.__tsPending = null";

    public static readonly string Accept =
        $"if (!({Blocked})) {{ "
        + "const pending = window.__tsPending, target = " + Target + "; "
        + "const form = pending && (pending.form.isConnected && pending.target === target(pending.form) ? pending.form : Array.from(document.forms).find(candidate => target(candidate) === pending.target)); "
        + "if (form) { "
        + "const previous = pending.submitter, submitter = previous && previous.isConnected && previous.form === form ? previous : previous && previous.name ? Array.from(form.querySelectorAll('button[type=submit], input[type=submit]')).find(button => button.name === previous.name && button.value === previous.value) : undefined; "
        + "pending.form = form; pending.submitter = submitter || null; "
        + $"if (${TypedSignal}) {{ const typed = form.querySelector('input[name={NameField}]') || form.appendChild(Object.assign(document.createElement('input'), {{ type: 'hidden', name: '{NameField}' }})); typed.value = ${EntrySignal}.trim(); }} "
        + $"if (form.checkValidity()) {{ window.__tsConfirmForm = form; form.__tsConfirmStarted = false; ${ErrorSignal} = ''; }} "
        + $"else {{ window.__tsPending = null; ${OpenSignal} = false; }} "
        + "form.__tsConfirmed = true; "
        + "try { form.requestSubmit(submitter || undefined); } finally { form.__tsConfirmed = false; } "
        + $"setTimeout(() => {{ if (window.__tsConfirmForm === form && !form.__tsConfirmStarted) {{ {Close}; {RestoreFocus}; }} }}, 1500); "
        + $"}} else if (pending) {{ ${ErrorSignal} = {DashboardJson.JsString(ChangedMessage)}; requestAnimationFrame(() => document.getElementById({DashboardJson.JsString(CancelId)})?.focus()); "
        + $"}} else {{ {Close}; }} }}";

    public static readonly string Track =
        "const form = window.__tsConfirmForm, detail = evt.detail; "
        + "if (form && detail?.el === form) { "
        + $"if (detail.type === 'started') {{ form.__tsConfirmStarted = true; ${BusySignal} = true; {ClearFieldErrors} }} "
        + "else if (detail.type === 'error' || detail.type === 'retries-failed' || detail.argsRaw?.selector === '#ts-toast') { const failed = detail.type === 'error' || detail.type === 'retries-failed'; "
        + "queueMicrotask(() => { const toast = document.querySelector('#ts-toast .toast:last-child:is(.toast-warn, .toast-danger)'); "
        + $"if (toast) {{ ${ErrorSignal} = (toast.querySelector('.ts-toast-message') || toast).textContent.trim(); toast.remove(); }} else if (failed) {{ ${ErrorSignal} = {DashboardJson.JsString(FailedMessage)}; }} }}); }} "
        + "else if (detail.type === 'finished') { form.__tsConfirmStarted = false; window.__tsConfirmForm = null; "
        + $"queueMicrotask(() => {{ ${BusySignal} = false; "
        + $"if (${ErrorSignal}) {{ requestAnimationFrame(() => document.getElementById({DashboardJson.JsString(CancelId)})?.focus()); }} "
        + "else { const pending = window.__tsPending, slot = Array.from(form.querySelectorAll('[data-field-error-for]')).find(item => !item.hidden && item.textContent.trim()); "
        + $"if (slot) {{ window.tsFocusSettle?.cancel(); {Close}; {FocusFieldError} }} else {{ {Close}; {RestoreFocus}; }} }} }}); }} }}";

    private const string ClearFieldErrors =
        "form.querySelectorAll('[data-field-error-for]').forEach(item => { item.hidden = true; item.textContent = ''; document.getElementById(item.dataset.fieldErrorFor)?.removeAttribute('aria-invalid'); });";

    private const string FocusFieldError =
        "requestAnimationFrame(() => { const field = document.getElementById(slot.dataset.fieldErrorFor); if (field) { field.setAttribute('aria-invalid', 'true'); field.scrollIntoView({ block: 'nearest' }); field.focus(); field.select?.(); } });";

    public static readonly string Dismiss =
        $"if (!${BusySignal}) {{ ${OpenSignal} = false; const pending = window.__tsPending; window.__tsPending = null; window.__tsConfirmForm = null; "
        + "const back = [pending?.submitter, pending?.opener].find(item => item && item.isConnected && item.getClientRects().length), dialog = pending?.form?.closest('dialog.action-dialog'); "
        + "if (dialog?.isConnected) { dialog.returnValue = ''; dialog.showModal(); } "
        + $"requestAnimationFrame(() => (back && back.isConnected && back.getClientRects().length ? back : document.getElementById({DashboardJson.JsString(DashboardTabs.MainId)}))?.focus()); }}";

    public static readonly string Escape = $"${OpenSignal} && evt.key === 'Escape' && (evt.preventDefault(), {Wrap(Dismiss)})";

    public static readonly string Backdrop = $"evt.target === el && {Wrap(Dismiss)}";

    public static readonly string FocusOnOpen =
        $"${OpenSignal} && (${DashboardTabs.LoadingSignal} "
        + $"? (window.__tsPending = null, ${OpenSignal} = false) "
        + $": (window.tsDialogs?.openInline(el, ${TypedSignal} ? {DashboardJson.JsString("#" + InputId)} : {DashboardJson.JsString("#" + CancelId)}), "
        + $"requestAnimationFrame(() => document.getElementById(${TypedSignal} ? {DashboardJson.JsString(InputId)} : {DashboardJson.JsString(CancelId)})?.focus())))";

    public const string TrapFocus = DashboardDialog.TrapFocus;

    public static string Guard(string postExpression, string title, string message, string label, bool danger = true, string? target = null, string? typed = null, string? busyLabel = null, string? targetKind = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(postExpression);
        return $"(el.__tsConfirmed ? (el.__tsConfirmed = false, {postExpression}) : "
            + $"(el.closest('dialog.action-dialog')?.close('submitted'), window.__tsPending = {{ form: el, submitter: evt.submitter || null, opener: document.activeElement && document.activeElement !== document.body ? document.activeElement : null, target: ({Target})(el) }}, "
            + $"{Fill(DashboardJson.JsString(title), DashboardJson.JsString(message), label, danger, DashboardJson.JsString(target ?? string.Empty), typed, busyLabel, targetKind)}))";
    }

    public static string Fill(string titleExpression, string messageExpression, string label, bool danger, string targetExpression, string? typed = null, string? busyLabel = null, string? targetKind = null) =>
        $"${TitleSignal} = {titleExpression}, ${MessageSignal} = ({messageExpression}), "
        + $"${LabelSignal} = {DashboardJson.JsString(label)}, ${DangerSignal} = {(danger ? "true" : "false")}, "
        + $"${TargetSignal} = ({targetExpression}) || '', ${TargetKindSignal} = {DashboardJson.JsString(targetKind ?? string.Empty)}, "
        + $"${TypedSignal} = {DashboardJson.JsString(typed ?? string.Empty)}, ${EntrySignal} = '', "
        + $"${BusyLabelSignal} = {DashboardJson.JsString(busyLabel ?? string.Empty)}, ${BusySignal} = false, ${ErrorSignal} = '', ${OpenSignal} = true";

    public static IReadOnlyDictionary<string, object?> Signals() =>
        new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [OpenSignal] = false,
            [TitleSignal] = string.Empty,
            [MessageSignal] = string.Empty,
            [LabelSignal] = "Confirm",
            [DangerSignal] = true,
            [TargetSignal] = string.Empty,
            [TargetKindSignal] = string.Empty,
            [TypedSignal] = string.Empty,
            [EntrySignal] = string.Empty,
            [BusySignal] = false,
            [BusyLabelSignal] = string.Empty,
            [ErrorSignal] = string.Empty,
        };

    private static string Wrap(string statements) => $"(() => {{ {statements}; }})()";
}

public static class DashboardDialog
{
    private const string Focusable =
        "a[href], button:not([disabled]), input:not([disabled]):not([type=hidden]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex=\"-1\"])";

    private static readonly string Restore =
        $"const back = window.__tsDialogReturn; window.__tsDialogReturn = null; "
        + $"requestAnimationFrame(() => (back && back.isConnected ? back : window.tsFocusSettle ? null : document.getElementById({DashboardJson.JsString(DashboardTabs.MainId)}))?.focus())";

    public const string TrackFocus = "window.__tsLastFocus = evt.target";

    public static readonly string Dismiss =
        $"(!window.tsDialogs || window.tsDialogs.allowDismiss(el)) && (() => {{ el.closest('[role=dialog], [role=alertdialog]').remove(); ${DashboardTabs.DialogSignal} = false; {Restore}; }})()";

    public const string TrapFocus =
        "evt.key === 'Tab' && (() => { const items = [...el.querySelectorAll('" + Focusable + "')].filter(item => item.getClientRects().length > 0); "
        + "if (items.length === 0) { evt.preventDefault(); return; } const first = items[0], last = items[items.length - 1]; "
        + "if (!el.contains(document.activeElement)) { evt.preventDefault(); first.focus(); } "
        + "else if (evt.shiftKey && document.activeElement === first) { evt.preventDefault(); last.focus(); } "
        + "else if (!evt.shiftKey && document.activeElement === last) { evt.preventDefault(); first.focus(); } })()";

    public static string Open() => OpenCore(null, false);

    public static string Open(string focusSelector, bool guard = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(focusSelector);
        return OpenCore(focusSelector, guard);
    }

    private static string OpenCore(string? focusSelector, bool guard)
    {
        var focus = focusSelector is null ? "null" : DashboardJson.JsString(focusSelector);
        var options = guard ? "{ guard: 'always' }" : "null";
        var fallback = focusSelector is null
            ? string.Empty
            : $"; window.tsDialogs || requestAnimationFrame(() => el.querySelector({focus})?.focus())";
        return "window.__tsDialogReturn = document.activeElement && document.activeElement !== document.body ? document.activeElement : window.__tsLastFocus; "
            + $"${DashboardTabs.DialogSignal} = true; "
            + $"window.tsDialogs?.openInline(el, {focus}, {options}){fallback}";
    }

    public static string EscapeFocuses(string dismissSelector)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dismissSelector);
        return $"evt.key === 'Escape' && (evt.preventDefault(), el.querySelector({DashboardJson.JsString(dismissSelector)})?.focus())";
    }

    public static string DismissScript(string dialogId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dialogId);
        return $"document.getElementById({DashboardJson.JsString(dialogId)})?.remove(); {Restore};";
    }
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

    public static string MatchCount(string signal, string tableId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(signal);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableId);
        return $"[...document.querySelectorAll({DashboardJson.JsString($"#{tableId} [data-filter-text]")})].filter(row => row.dataset.filterText.includes(${signal}.trim().toLowerCase())).length.toLocaleString('en-US')";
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
